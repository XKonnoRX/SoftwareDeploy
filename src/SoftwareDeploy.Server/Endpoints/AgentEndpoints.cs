using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SoftwareDeploy.Server.Data;
using SoftwareDeploy.Server.Services;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Server.Endpoints;

public static partial class AgentIdentity
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9\-_]{0,62}$")]
    private static partial Regex NameRegex();

    /// <summary>
    /// Имя устройства берётся из машинной учётной записи, которой агент прошёл Kerberos/NTLM
    /// (DOMAIN\PC01$). Агент не может выдать себя за другой компьютер.
    /// </summary>
    public static (string Name, string? Domain)? Resolve(HttpContext ctx, DeployOptions o)
    {
        if (ctx.User.Identity is { IsAuthenticated: true, Name: { } n })
        {
            var slash = n.IndexOf('\\');
            var domain = slash > 0 ? n[..slash] : null;
            var account = slash >= 0 ? n[(slash + 1)..] : n;
            if (account.EndsWith('$') && NameRegex().IsMatch(account[..^1])) return (account[..^1], domain);
            if (!o.DevMode) return null;
        }

        if (o.DevMode && ctx.Request.Headers["X-Device-Name"].FirstOrDefault() is { } h && NameRegex().IsMatch(h))
            return (h, null);

        return null;
    }

    public static bool IsMachineAccount(ClaimsPrincipal user) =>
        user.Identity is { IsAuthenticated: true, Name: { } n } && n.EndsWith('$');
}

public static class AgentEndpoints
{
    public const string Policy = "Agent";

    public static void MapAgentApi(this WebApplication app)
    {
        var g = app.MapGroup("/api/agent").RequireAuthorization(Policy);

        g.MapPost("/hello", async (AgentHello hello, HttpContext ctx, DeployDb db, DeviceRegistry registry,
            IOptions<DeployOptions> opt, CancellationToken ct) =>
        {
            if (AgentIdentity.Resolve(ctx, opt.Value) is not { } id) return Results.Unauthorized();
            var device = await registry.TouchAsync(db, id.Name, id.Domain ?? hello.Domain, ctx.ClientIp(), ct);
            device.OsVersion = Trim(hello.OsVersion, 200);
            device.AgentVersion = Trim(hello.AgentVersion, 50);
            await db.SaveChangesAsync(ct);
            await registry.RefreshDirectoryAsync(db, device, ct);
            return Results.Ok(new AgentHelloResponse(device.Id, device.Name));
        });

        g.MapGet("/stream", async (HttpContext ctx, DeployDb db, DeviceRegistry registry, AgentConnections connections,
            AdminEvents events, IOptions<DeployOptions> opt, ILoggerFactory lf) =>
        {
            var log = lf.CreateLogger("AgentStream");
            if (AgentIdentity.Resolve(ctx, opt.Value) is not { } id)
            {
                ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            var ct = ctx.RequestAborted;
            var device = await registry.TouchAsync(db, id.Name, id.Domain, ctx.ClientIp(), ct);
            var session = connections.Connect(device.Id, ctx.ClientIp());
            log.LogInformation("Агент {Name} онлайн ({Ip})", device.Name, ctx.ClientIp());
            events.Publish("device", new { deviceId = device.Id, deviceName = device.Name, online = true, timeUtc = DateTime.UtcNow });

            try
            {
                // Сразу при подключении отдаём актуальное желаемое состояние.
                var calc = await DesiredStateCalculator.LoadAsync(db, ct);
                session.Channel.Writer.TryWrite(SseMessage.Json(SseEvents.DesiredState, calc.BuildState(device)));
                var releases = await AgentReleaseSelector.LoadAsync(db, opt.Value, ct);
                session.Channel.Writer.TryWrite(SseMessage.Json(SseEvents.AgentUpdate, releases.MessageFor(device.Id)));
                await Sse.RunAsync(ctx, session.Channel.Reader, TimeSpan.FromSeconds(20), ct);
            }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            finally
            {
                if (connections.Disconnect(session))
                {
                    log.LogInformation("Агент {Name} офлайн", device.Name);
                    events.Publish("device", new { deviceId = device.Id, deviceName = device.Name, online = false, timeUtc = DateTime.UtcNow });
                    try
                    {
                        await db.Devices.Where(d => d.Id == device.Id)
                            .ExecuteUpdateAsync(s => s.SetProperty(d => d.LastSeenUtc, DateTime.UtcNow), CancellationToken.None);
                    }
                    catch (Exception ex) { log.LogDebug(ex, "LastSeen не обновлён"); }
                }
            }
        });

        g.MapGet("/state", async (HttpContext ctx, DeployDb db, DeviceRegistry registry, IOptions<DeployOptions> opt, CancellationToken ct) =>
        {
            if (AgentIdentity.Resolve(ctx, opt.Value) is not { } id) return Results.Unauthorized();
            var device = await registry.TouchAsync(db, id.Name, id.Domain, ctx.ClientIp(), ct);
            var calc = await DesiredStateCalculator.LoadAsync(db, ct);
            return Results.Ok(calc.BuildState(device));
        });

        g.MapPost("/inventory", async (InventoryReport report, HttpContext ctx, DeployDb db, DeviceRegistry registry,
            InventoryService inventory, IOptions<DeployOptions> opt, CancellationToken ct) =>
        {
            if (AgentIdentity.Resolve(ctx, opt.Value) is not { } id) return Results.Unauthorized();
            if (report.Apps.Count > 20000) return Results.BadRequest("Слишком большой инвентарь");
            var device = await registry.TouchAsync(db, id.Name, id.Domain, ctx.ClientIp(), ct);
            var apps = report.Apps.Select(a => a with
            {
                Key = Trim(a.Key, 400)!, Name = Trim(a.Name, 400)!, Version = Trim(a.Version, 100),
                Publisher = Trim(a.Publisher, 300), InstallDate = Trim(a.InstallDate, 20), Scope = Trim(a.Scope, 100)!,
            }).ToList();
            var changes = await inventory.ApplySnapshotAsync(db, device, apps, ct);
            return Results.Ok(new { changes });
        });

        g.MapPost("/status", async (StatusReport[] reports, HttpContext ctx, DeployDb db, DeviceRegistry registry,
            AdminEvents events, IOptions<DeployOptions> opt, CancellationToken ct) =>
        {
            if (AgentIdentity.Resolve(ctx, opt.Value) is not { } id) return Results.Unauthorized();
            var device = await registry.TouchAsync(db, id.Name, id.Domain, ctx.ClientIp(), ct);
            var packageIds = reports.Select(r => r.PackageId).Distinct().ToList();
            var packages = await db.Packages.AsNoTracking().Where(p => packageIds.Contains(p.Id)).ToDictionaryAsync(p => p.Id, ct);
            var versionIds = reports.Select(r => r.VersionId).Distinct().ToList();
            var versions = await db.PackageVersions.AsNoTracking().Where(v => versionIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, ct);
            var statuses = await db.DeploymentStatuses.Where(s => s.DeviceId == device.Id && packageIds.Contains(s.PackageId))
                .ToDictionaryAsync(s => s.PackageId, ct);

            foreach (var r in reports.OrderBy(r => r.TimeUtc))
            {
                if (!packages.TryGetValue(r.PackageId, out var pkg)) continue;
                var message = Trim(r.Message, 2000);
                if (!statuses.TryGetValue(r.PackageId, out var st))
                {
                    st = new DeploymentStatus { DeviceId = device.Id, PackageId = r.PackageId };
                    db.DeploymentStatuses.Add(st);
                    statuses[r.PackageId] = st;
                }
                else if (st.State == r.State && st.VersionId == r.VersionId && st.ExitCode == r.ExitCode
                         && st.Message == message && st.RebootRequired == r.RebootRequired)
                {
                    continue;
                }

                st.VersionId = r.VersionId;
                st.State = r.State;
                st.ExitCode = r.ExitCode;
                st.Message = message;
                st.RebootRequired = r.RebootRequired;
                st.UpdatedUtc = DateTime.UtcNow;

                db.DeploymentLogs.Add(new DeploymentLog
                {
                    TimeUtc = DateTime.UtcNow, DeviceId = device.Id, PackageId = r.PackageId, VersionId = r.VersionId,
                    State = r.State, ExitCode = r.ExitCode, Message = message,
                });

                events.Publish("status", new
                {
                    deviceId = device.Id, deviceName = device.Name, packageId = pkg.Id, packageName = pkg.Name,
                    version = versions.GetValueOrDefault(r.VersionId)?.Version, state = r.State.ToString(),
                    exitCode = r.ExitCode, message, rebootRequired = r.RebootRequired, timeUtc = DateTime.UtcNow,
                });
            }
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });

        g.MapGet("/files/{versionId:int}", async (int versionId, DeployDb db, PackageStorage storage, CancellationToken ct) =>
        {
            var v = await db.PackageVersions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == versionId, ct);
            if (v == null) return Results.NotFound();
            var path = storage.GetPath(v.StoredFileName);
            if (!File.Exists(path)) return Results.NotFound();
            return Results.File(path, "application/octet-stream", v.FileName, enableRangeProcessing: true);
        });
    }

    private static string? Trim(string? s, int max) => s == null ? null : s.Length <= max ? s : s[..max];
}

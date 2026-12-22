using System.Diagnostics;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SoftwareDeploy.Server.Data;
using SoftwareDeploy.Server.Services;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Server.Endpoints;

/// <summary>
/// Выбирает версию агента для устройства: самую новую из включённых для него
/// (для всех или для его коллекции). Если новую выключить, агент вернётся на предыдущую.
/// </summary>
public sealed class AgentReleaseSelector
{
    private readonly List<AgentRelease> _releases;
    private readonly HashSet<(int CollectionId, int DeviceId)> _members;
    private readonly int _jitter;

    private AgentReleaseSelector(List<AgentRelease> releases, HashSet<(int, int)> members, int jitter)
    {
        _releases = releases;
        _members = members;
        _jitter = jitter;
    }

    public static async Task<AgentReleaseSelector> LoadAsync(DeployDb db, DeployOptions options, CancellationToken ct)
    {
        var releases = await db.AgentReleases.AsNoTracking().Where(r => r.Rollout != AgentRollout.Off).ToListAsync(ct);
        releases.Sort((a, b) => VersionUtil.Compare(b.Version, a.Version));
        var collectionIds = releases.Where(r => r.Rollout == AgentRollout.Collection).Select(r => r.CollectionId).ToList();
        var members = collectionIds.Count == 0
            ? []
            : (await db.CollectionMembers.AsNoTracking().Where(m => collectionIds.Contains(m.CollectionId)).ToListAsync(ct))
                .Select(m => (m.CollectionId, m.DeviceId)).ToHashSet();
        return new AgentReleaseSelector(releases, members, Math.Max(0, options.AgentUpdateJitterSeconds));
    }

    public AgentRelease? For(int deviceId) => _releases.FirstOrDefault(r =>
        r.Rollout == AgentRollout.All || r.CollectionId is { } c && _members.Contains((c, deviceId)));

    public AgentUpdateMessage MessageFor(int deviceId) => new(
        For(deviceId) is { } r ? new AgentUpdateOffer(r.Id, r.Version, r.Sha256, r.Size, _jitter) : null);
}

public sealed record AgentRolloutRequest(AgentRollout Rollout, int? CollectionId);

public static class AgentUpdateEndpoints
{
    /// <summary>Более старые агенты не умеют обновляться: перейдя на них, машина «застрянет».</summary>
    private const string MinVersion = "1.1.0";

    public static void MapAgentUpdateApi(this WebApplication app)
    {
        MapAgent(app.MapGroup("/api/agent").RequireAuthorization(AgentEndpoints.Policy));

        var admin = app.MapGroup("/api/admin/agent-releases").RequireAuthorization(AdminEndpoints.Policy);
        admin.AddEndpointFilter(AdminEndpoints.RequireCsrfHeader);
        MapAdmin(admin);
    }

    private static void MapAgent(RouteGroupBuilder g)
    {
        g.MapGet("/agent-files/{id:int}", async (int id, DeployDb db, PackageStorage storage, CancellationToken ct) =>
        {
            var r = await db.AgentReleases.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r == null) return Results.NotFound();
            var path = storage.GetPath(r.StoredFileName);
            return File.Exists(path)
                ? Results.File(path, "application/octet-stream", "SoftwareDeploy.Agent.exe", enableRangeProcessing: true)
                : Results.NotFound();
        });

        g.MapPost("/update-status", async (AgentUpdateReport report, HttpContext ctx, DeployDb db, DeviceRegistry registry,
            AdminEvents events, IOptions<DeployOptions> opt, CancellationToken ct) =>
        {
            if (AgentIdentity.Resolve(ctx, opt.Value) is not { } id) return Results.Unauthorized();
            var device = await registry.TouchAsync(db, id.Name, id.Domain, ctx.ClientIp(), ct);
            var version = report.Version.Length <= 50 ? report.Version : report.Version[..50];
            var message = report.Message is { Length: > 2000 } m ? m[..2000] : report.Message;

            var st = await db.AgentUpdateStatuses.FirstOrDefaultAsync(s => s.DeviceId == device.Id, ct);
            if (st == null)
            {
                st = new AgentUpdateStatus { DeviceId = device.Id, Version = version };
                db.AgentUpdateStatuses.Add(st);
            }
            st.Version = version;
            st.State = report.State;
            st.Message = message;
            st.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);

            events.Publish("agent-update", new
            {
                deviceId = device.Id, deviceName = device.Name, version, state = report.State.ToString(), message, timeUtc = st.UpdatedUtc,
            });
            return Results.Ok();
        });
    }

    private static void MapAdmin(RouteGroupBuilder g)
    {
        g.MapGet("", async (DeployDb db, AgentConnections conns, IOptions<DeployOptions> opt, CancellationToken ct) =>
        {
            var selector = await AgentReleaseSelector.LoadAsync(db, opt.Value, ct);
            var releases = await db.AgentReleases.AsNoTracking().ToListAsync(ct);
            releases.Sort((a, b) => VersionUtil.Compare(b.Version, a.Version));
            var collections = await db.Collections.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Name, ct);
            var statuses = await db.AgentUpdateStatuses.AsNoTracking().ToDictionaryAsync(s => s.DeviceId, ct);
            var devices = await db.Devices.AsNoTracking().OrderBy(d => d.Name)
                .Select(d => new { d.Id, d.Name, d.AgentVersion }).ToListAsync(ct);

            return Results.Ok(new
            {
                minVersion = MinVersion,
                releases = releases.Select(r => new
                {
                    r.Id, r.Version, r.Sha256, r.Size, r.Rollout, r.CollectionId,
                    collectionName = r.CollectionId is { } c ? collections.GetValueOrDefault(c) : null,
                    r.CreatedUtc, r.CreatedBy, devices = devices.Count(d => d.AgentVersion == r.Version),
                }),
                devices = devices.Select(d =>
                {
                    var target = selector.For(d.Id)?.Version;
                    var st = statuses.GetValueOrDefault(d.Id);
                    return new
                    {
                        d.Id, d.Name, d.AgentVersion, targetVersion = target, online = conns.IsOnline(d.Id),
                        needsUpdate = target != null && target != d.AgentVersion,
                        // Агент до 1.1.0 обновляться не умеет: его один раз ставят Install-Agent.ps1.
                        manual = VersionUtil.Compare(d.AgentVersion, MinVersion) < 0,
                        updateVersion = st?.Version, updateState = st?.State, updateMessage = st?.Message, updateUtc = st?.UpdatedUtc,
                    };
                }),
            });
        });

        g.MapPost("", async (HttpContext ctx, DeployDb db, PackageStorage storage, StatePushQueue push, CancellationToken ct) =>
        {
            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
            if (!ctx.Request.HasFormContentType) return AdminEndpoints.Error("Ожидается multipart/form-data");
            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0) return AdminEndpoints.Error("Файл не передан");
            if (!Enum.TryParse<AgentRollout>(form["rollout"], out var rollout) || !Enum.IsDefined(rollout))
                return AdminEndpoints.Error("Укажите, кому раздавать версию");
            int? collectionId = int.TryParse(form["collectionId"], out var cid) ? cid : null;
            if (await CheckTarget(db, rollout, collectionId, ct) is { } bad) return AdminEndpoints.Error(bad);

            string stored, sha;
            long size;
            await using (var s = file.OpenReadStream())
                (stored, sha, size) = await storage.SaveAsync(s, "agent.exe", ct);

            var keep = false;
            try
            {
                var info = FileVersionInfo.GetVersionInfo(storage.GetPath(stored));
                if (info.ProductName != "SoftwareDeploy.Agent" || info.FileVersion == null)
                    return AdminEndpoints.Error("Это не SoftwareDeploy.Agent.exe. Возьмите файл из publish\\Agent после build.ps1");
                if (size < 20_000_000)
                    return AdminEndpoints.Error("Файл слишком мал: нужен self-contained exe из publish\\Agent, а не из bin");
                var version = $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}";
                if (VersionUtil.Compare(version, MinVersion) < 0)
                    return AdminEndpoints.Error($"Версия {version} не умеет обновляться сама. Нужна {MinVersion} или новее");
                if (await db.AgentReleases.AnyAsync(r => r.Version == version, ct))
                    return AdminEndpoints.Error($"Версия {version} уже загружена. Увеличьте <Version> в SoftwareDeploy.Agent.csproj и соберите заново", 409);

                var release = new AgentRelease
                {
                    Version = version, StoredFileName = stored, Sha256 = sha, Size = size, Rollout = rollout,
                    CollectionId = rollout == AgentRollout.Collection ? collectionId : null,
                    CreatedUtc = DateTime.UtcNow, CreatedBy = ctx.UserName(),
                };
                db.AgentReleases.Add(release);
                AdminEndpoints.AddAudit(db, ctx, "agent.release.create", $"{version}, {rollout}, sha256 {sha}");
                await db.SaveChangesAsync(ct);
                keep = true;
                push.PushAll();
                return Results.Ok(new { release.Id, release.Version });
            }
            finally
            {
                if (!keep) storage.Delete(stored);
            }
        });

        g.MapPut("/{id:int}", async (int id, AgentRolloutRequest req, HttpContext ctx, DeployDb db, StatePushQueue push, CancellationToken ct) =>
        {
            var r = await db.AgentReleases.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r == null) return Results.NotFound();
            if (await CheckTarget(db, req.Rollout, req.CollectionId, ct) is { } bad) return AdminEndpoints.Error(bad);
            r.Rollout = req.Rollout;
            r.CollectionId = req.Rollout == AgentRollout.Collection ? req.CollectionId : null;
            AdminEndpoints.AddAudit(db, ctx, "agent.release.rollout", $"{r.Version}: {r.Rollout} {r.CollectionId}");
            await db.SaveChangesAsync(ct);
            push.PushAll();
            return Results.Ok();
        });

        g.MapDelete("/{id:int}", async (int id, HttpContext ctx, DeployDb db, PackageStorage storage, StatePushQueue push, CancellationToken ct) =>
        {
            var r = await db.AgentReleases.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (r == null) return Results.NotFound();
            db.AgentReleases.Remove(r);
            AdminEndpoints.AddAudit(db, ctx, "agent.release.delete", r.Version);
            await db.SaveChangesAsync(ct);
            storage.Delete(r.StoredFileName);
            push.PushAll();
            return Results.Ok();
        });
    }

    private static async Task<string?> CheckTarget(DeployDb db, AgentRollout rollout, int? collectionId, CancellationToken ct)
    {
        if (!Enum.IsDefined(rollout)) return "Неизвестный режим раздачи";
        if (rollout != AgentRollout.Collection) return null;
        return collectionId is { } id && await db.Collections.AnyAsync(c => c.Id == id, ct) ? null : "Выберите коллекцию";
    }
}

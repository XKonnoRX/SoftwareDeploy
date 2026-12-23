using System.Security.Principal;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SoftwareDeploy.Server.Data;
using SoftwareDeploy.Server.Services;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Server.Endpoints;

public sealed record PackageRequest(string Name, string? Description);

public sealed record VersionFields(
    string? Version,
    InstallerType? InstallerType,
    string? InstallArgs,
    string? UninstallCommand,
    string? SuccessExitCodes,
    int? TimeoutMinutes,
    DetectionType? DetectionType,
    string? DetectionProductCode,
    string? DetectionDisplayName,
    string? DetectionFilePath,
    string? DetectionScript,
    bool? DetectionCheckVersion,
    string? Notes,
    bool? IsRetired);

public sealed record AssignmentRequest(
    int PackageId,
    TargetType TargetType,
    string? TargetValue,
    string? TargetDisplay,
    AssignmentIntent Intent,
    int? PinnedVersionId);

public sealed record AssignmentUpdate(bool? Enabled, AssignmentIntent? Intent, int? PinnedVersionId, bool ClearPin);

/// <summary>Удалить программу (любую, не только поставленную агентом) с устройств цели.</summary>
public sealed record RemovalRequest(
    string Name,
    string? UninstallCommand,
    TargetType TargetType,
    string? TargetValue,
    string? TargetDisplay);

public sealed record CollectionRequest(string Name, string? Description);

public sealed record MembersRequest(int[] DeviceIds);

public sealed record ReevaluateRequest(bool ResetFailures);

public static partial class AdminEndpoints
{
    public const string Policy = "Admin";

    [GeneratedRegex(@"^\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}$")]
    private static partial Regex GuidRegex();

    public static void MapAdminApi(this WebApplication app)
    {
        var g = app.MapGroup("/api/admin").RequireAuthorization(Policy);

        // Защита от CSRF: браузер сам подставляет Windows-учётку, поэтому любые изменяющие запросы
        // обязаны нести собственный заголовок (его нельзя отправить с чужого сайта без CORS preflight).
        g.AddEndpointFilter(RequireCsrfHeader);

        MapGeneral(g);
        MapDevices(g);
        MapPackages(g);
        MapAssignments(g);
        MapCollections(g);
        MapReports(g);
    }

    internal static async ValueTask<object?> RequireCsrfHeader(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var req = ctx.HttpContext.Request;
        if (!HttpMethods.IsGet(req.Method) && !HttpMethods.IsHead(req.Method)
            && req.Headers["X-Requested-With"] != "SoftwareDeploy")
            return Results.BadRequest(new { error = "Отсутствует заголовок X-Requested-With" });
        return await next(ctx);
    }

    internal static void AddAudit(DeployDb db, HttpContext ctx, string action, string? details) =>
        db.Audit.Add(new AuditEntry { TimeUtc = DateTime.UtcNow, User = ctx.UserName(), Action = action, Details = details });

    internal static IResult Error(string message, int status = 400) => Results.Json(new { error = message }, statusCode: status);

    // ---------------------------------------------------------------- общее

    private static void MapGeneral(RouteGroupBuilder g)
    {
        g.MapGet("/me", (HttpContext ctx, IOptions<DeployOptions> opt, IDirectoryService dir) => Results.Ok(new
        {
            user = ctx.UserName(),
            devMode = opt.Value.DevMode,
            adEnabled = dir.Enabled,
            serverVersion = typeof(AdminEndpoints).Assembly.GetName().Version?.ToString(3),
        }));

        g.MapGet("/summary", async (DeployDb db, AgentConnections conns, CancellationToken ct) =>
        {
            var calc = await DesiredStateCalculator.LoadAsync(db, ct);
            var devices = await db.Devices.AsNoTracking().ToListAsync(ct);
            var statuses = await db.DeploymentStatuses.AsNoTracking().ToListAsync(ct);
            var byDevice = statuses.GroupBy(s => s.DeviceId).ToDictionary(x => x.Key, x => x.ToDictionary(s => s.PackageId));
            int assigned = 0, compliant = 0, failed = 0, inProgress = 0, reboot = 0;
            foreach (var d in devices)
            {
                var st = byDevice.GetValueOrDefault(d.Id);
                foreach (var item in calc.Resolve(d))
                {
                    assigned++;
                    var s = st?.GetValueOrDefault(item.Package.Id);
                    var eff = Compliance.Effective(item, s);
                    if (Compliance.IsCompliant(item, eff)) compliant++;
                    else if (eff == DeploymentState.Failed) failed++;
                    else if (eff is DeploymentState.Downloading or DeploymentState.Installing or DeploymentState.Uninstalling) inProgress++;
                    if (s?.RebootRequired == true) reboot++;
                }
            }
            return Results.Ok(new
            {
                devices = devices.Count,
                online = conns.OnlineCount,
                packages = await db.Packages.CountAsync(ct),
                assignments = await db.Assignments.CountAsync(ct),
                deployments = assigned, compliant, failed, inProgress, pending = assigned - compliant - failed - inProgress,
                rebootRequired = reboot,
            });
        });

        g.MapGet("/events", async (HttpContext ctx, AdminEvents events) =>
        {
            var (id, reader) = events.Subscribe();
            try { await Sse.RunAsync(ctx, reader, TimeSpan.FromSeconds(20), ctx.RequestAborted); }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            finally { events.Unsubscribe(id); }
        });

        g.MapGet("/directory/groups", async (string? q, IDirectoryService dir, CancellationToken ct) =>
        {
            if (!dir.Enabled) return Results.Ok(Array.Empty<DirectoryObject>());
            try { return Results.Ok(await dir.SearchGroupsAsync(q ?? "", ct)); }
            catch (Exception ex) { return Error("Ошибка запроса к AD: " + ex.Message, 502); }
        });

        g.MapGet("/directory/ous", async (string? q, IDirectoryService dir, CancellationToken ct) =>
        {
            if (!dir.Enabled) return Results.Ok(Array.Empty<DirectoryObject>());
            try { return Results.Ok(await dir.SearchContainersAsync(q ?? "", ct)); }
            catch (Exception ex) { return Error("Ошибка запроса к AD: " + ex.Message, 502); }
        });
    }

    // ---------------------------------------------------------------- устройства

    private static void MapDevices(RouteGroupBuilder g)
    {
        g.MapGet("/devices", async (DeployDb db, AgentConnections conns, CancellationToken ct) =>
        {
            var calc = await DesiredStateCalculator.LoadAsync(db, ct);
            var devices = await db.Devices.AsNoTracking().OrderBy(d => d.Name).ToListAsync(ct);
            var statuses = (await db.DeploymentStatuses.AsNoTracking().ToListAsync(ct))
                .GroupBy(s => s.DeviceId).ToDictionary(x => x.Key, x => x.ToDictionary(s => s.PackageId));
            var swCounts = await db.InstalledSoftware.GroupBy(s => s.DeviceId)
                .Select(x => new { x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);

            return Results.Ok(devices.Select(d =>
            {
                var st = statuses.GetValueOrDefault(d.Id);
                var items = calc.Resolve(d);
                var states = items.Select(i => (i, s: st?.GetValueOrDefault(i.Package.Id))).ToList();
                return new
                {
                    d.Id, d.Name, d.Domain, d.DnsName, d.OsVersion, d.AgentVersion, d.LastIp, d.LastSeenUtc, d.FirstSeenUtc,
                    online = conns.IsOnline(d.Id),
                    assigned = items.Count,
                    compliant = states.Count(x => Compliance.IsCompliant(x.i, Compliance.Effective(x.i, x.s))),
                    failed = states.Count(x => Compliance.Effective(x.i, x.s) == DeploymentState.Failed),
                    rebootRequired = states.Any(x => x.s?.RebootRequired == true),
                    software = swCounts.GetValueOrDefault(d.Id),
                    ou = OuOf(d.DistinguishedName),
                };
            }));
        });

        g.MapGet("/devices/{id:int}", async (int id, DeployDb db, AgentConnections conns, IDirectoryService dir, CancellationToken ct) =>
        {
            var d = await db.Devices.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
            if (d == null) return Results.NotFound();
            var calc = await DesiredStateCalculator.LoadAsync(db, ct);
            var statuses = await db.DeploymentStatuses.AsNoTracking().Where(s => s.DeviceId == id).ToListAsync(ct);
            var packages = await db.Packages.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
            var versions = await db.PackageVersions.AsNoTracking().ToDictionaryAsync(v => v.Id, ct);
            var items = calc.Resolve(d);

            var deployments = items.Select(i =>
            {
                var s = statuses.FirstOrDefault(x => x.PackageId == i.Package.Id);
                var eff = Compliance.Effective(i, s);
                return new
                {
                    packageId = i.Package.Id, packageName = i.Package.Name, version = i.Version.Version, versionId = i.Version.Id,
                    intent = i.Intent, targetType = i.Winner.TargetType, targetDisplay = i.Winner.TargetDisplay,
                    assignmentId = i.Winner.Id, state = eff, compliant = Compliance.IsCompliant(i, eff),
                    reportedState = s?.State, reportedVersion = s != null ? versions.GetValueOrDefault(s.VersionId)?.Version : null,
                    message = s?.Message, exitCode = s?.ExitCode, rebootRequired = s?.RebootRequired ?? false, updatedUtc = s?.UpdatedUtc,
                };
            }).ToList();

            var assignedIds = items.Select(i => i.Package.Id).ToHashSet();
            var unassigned = statuses.Where(s => !assignedIds.Contains(s.PackageId)).Select(s => new
            {
                packageId = s.PackageId, packageName = packages.GetValueOrDefault(s.PackageId)?.Name,
                version = versions.GetValueOrDefault(s.VersionId)?.Version, state = s.State, message = s.Message, updatedUtc = s.UpdatedUtc,
            });

            var collectionIds = await db.CollectionMembers.Where(m => m.DeviceId == id).Select(m => m.CollectionId).ToListAsync(ct);
            var collections = await db.Collections.AsNoTracking().Where(c => collectionIds.Contains(c.Id))
                .Select(c => new { c.Id, c.Name }).ToListAsync(ct);

            var software = await db.InstalledSoftware.AsNoTracking().Where(s => s.DeviceId == id)
                .OrderBy(s => s.Name).Select(s => new { s.Name, s.Version, s.Publisher, s.InstallDate, s.Scope }).ToListAsync(ct);

            var inventoryEvents = await db.InventoryEvents.AsNoTracking().Where(e => e.DeviceId == id)
                .OrderByDescending(e => e.Id).Take(200).ToListAsync(ct);

            var logs = (await db.DeploymentLogs.AsNoTracking().Where(l => l.DeviceId == id)
                .OrderByDescending(l => l.Id).Take(200).ToListAsync(ct))
                .Select(l => new
                {
                    l.TimeUtc, l.PackageId, packageName = packages.GetValueOrDefault(l.PackageId)?.Name,
                    version = versions.GetValueOrDefault(l.VersionId)?.Version, l.State, l.ExitCode, l.Message,
                });

            return Results.Ok(new
            {
                device = new
                {
                    d.Id, d.Name, d.Domain, d.DnsName, d.Sid, d.DistinguishedName, d.OsVersion, d.AgentVersion, d.LastIp,
                    d.FirstSeenUtc, d.LastSeenUtc, d.DirectoryRefreshedUtc, d.InventoryUpdatedUtc, online = conns.IsOnline(d.Id),
                },
                groups = d.GetGroupSids().Select(s => new { sid = s, name = dir.TranslateSid(s) }).OrderBy(x => x.name),
                collections, deployments, unassigned, software, inventoryEvents, logs,
            });
        });

        g.MapPost("/devices/{id:int}/reevaluate", (int id, ReevaluateRequest req, AgentConnections conns, StatePushQueue push) =>
        {
            if (!conns.IsOnline(id)) return Error("Устройство не в сети");
            push.PushDevice(id);
            conns.Send(id, SseMessage.Json(SseEvents.Reevaluate, new ReevaluateCommand(req.ResetFailures)));
            return Results.Ok();
        });

        g.MapPost("/devices/{id:int}/inventory", (int id, AgentConnections conns) =>
            conns.Send(id, new SseMessage(SseEvents.InventoryRequest, "{}")) ? Results.Ok() : Error("Устройство не в сети"));

        g.MapPost("/devices/{id:int}/refresh-directory", async (int id, DeployDb db, DeviceRegistry registry, StatePushQueue push, CancellationToken ct) =>
        {
            var d = await db.Devices.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (d == null) return Results.NotFound();
            var changed = await registry.RefreshDirectoryAsync(db, d, ct);
            push.PushDevice(id);
            return Results.Ok(new { changed });
        });

        g.MapDelete("/devices/{id:int}", async (int id, HttpContext ctx, DeployDb db, CancellationToken ct) =>
        {
            var d = await db.Devices.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (d == null) return Results.NotFound();
            db.Devices.Remove(d);
            db.Assignments.RemoveRange(db.Assignments.Where(a => a.TargetType == TargetType.Device && a.TargetValue == id.ToString()));
            AddAudit(db, ctx, "device.delete", d.Name);
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });
    }

    private static string? OuOf(string? dn)
    {
        if (dn == null) return null;
        // CN=PC01,OU=Workstations,DC=corp -> OU=Workstations,DC=corp (с учётом экранированных запятых)
        for (var i = 0; i < dn.Length; i++)
        {
            if (dn[i] == '\\') { i++; continue; }
            if (dn[i] == ',') return dn[(i + 1)..];
        }
        return null;
    }

    // ---------------------------------------------------------------- пакеты

    private static void MapPackages(RouteGroupBuilder g)
    {
        g.MapGet("/packages", async (DeployDb db, CancellationToken ct) =>
        {
            var calc = await DesiredStateCalculator.LoadAsync(db, ct);
            var devices = await db.Devices.AsNoTracking().ToListAsync(ct);
            var statuses = (await db.DeploymentStatuses.AsNoTracking().ToListAsync(ct))
                .ToDictionary(s => (s.DeviceId, s.PackageId));
            var stats = new Dictionary<int, (int targeted, int compliant, int failed)>();
            foreach (var d in devices)
            {
                foreach (var item in calc.Resolve(d))
                {
                    var eff = Compliance.Effective(item, statuses.GetValueOrDefault((d.Id, item.Package.Id)));
                    var cur = stats.GetValueOrDefault(item.Package.Id);
                    stats[item.Package.Id] = (cur.targeted + 1,
                        cur.compliant + (Compliance.IsCompliant(item, eff) ? 1 : 0),
                        cur.failed + (eff == DeploymentState.Failed ? 1 : 0));
                }
            }

            var packages = await db.Packages.AsNoTracking().Include(p => p.Versions).OrderBy(p => p.Name).ToListAsync(ct);
            var assignmentCounts = await db.Assignments.GroupBy(a => a.PackageId)
                .Select(x => new { x.Key, Count = x.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);

            return Results.Ok(packages.Select(p =>
            {
                var s = stats.GetValueOrDefault(p.Id);
                var latest = p.Versions.Where(v => !v.IsRetired).OrderByDescending(v => v.Id).FirstOrDefault();
                return new
                {
                    p.Id, p.Name, p.Description, p.CreatedUtc,
                    removalOnly = p.Versions.Count > 0 && p.Versions.All(v => v.RemovalOnly),
                    latestVersionId = latest?.Id, latestVersion = latest?.Version,
                    assignments = assignmentCounts.GetValueOrDefault(p.Id),
                    targeted = s.targeted, compliant = s.compliant, failed = s.failed,
                    versions = p.Versions.OrderByDescending(v => v.Id).Select(VersionDto),
                };
            }));
        });

        g.MapPost("/packages", async (PackageRequest req, HttpContext ctx, DeployDb db, CancellationToken ct) =>
        {
            var name = req.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 200) return Error("Укажите имя пакета (до 200 символов)");
            if (await db.Packages.AnyAsync(p => p.Name == name, ct)) return Error("Пакет с таким именем уже существует", 409);
            var p = new Package { Name = name, Description = req.Description?.Trim(), CreatedUtc = DateTime.UtcNow };
            db.Packages.Add(p);
            AddAudit(db, ctx, "package.create", name);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { p.Id });
        });

        g.MapPut("/packages/{id:int}", async (int id, PackageRequest req, HttpContext ctx, DeployDb db, CancellationToken ct) =>
        {
            var p = await db.Packages.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (p == null) return Results.NotFound();
            var name = req.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 200) return Error("Укажите имя пакета (до 200 символов)");
            if (await db.Packages.AnyAsync(x => x.Name == name && x.Id != id, ct)) return Error("Пакет с таким именем уже существует", 409);
            p.Name = name;
            p.Description = req.Description?.Trim();
            AddAudit(db, ctx, "package.update", name);
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });

        g.MapDelete("/packages/{id:int}", async (int id, HttpContext ctx, DeployDb db, PackageStorage storage, StatePushQueue push, CancellationToken ct) =>
        {
            var p = await db.Packages.Include(x => x.Versions).FirstOrDefaultAsync(x => x.Id == id, ct);
            if (p == null) return Results.NotFound();
            var files = p.Versions.Select(v => v.StoredFileName).ToList();
            db.Packages.Remove(p);
            AddAudit(db, ctx, "package.delete", p.Name);
            await db.SaveChangesAsync(ct);
            files.ForEach(storage.Delete);
            push.PushAll();
            return Results.Ok();
        });

        g.MapPost("/packages/{id:int}/versions", async (int id, HttpContext ctx, DeployDb db, PackageStorage storage,
            StatePushQueue push, ILoggerFactory lf, CancellationToken ct) =>
        {
            var log = lf.CreateLogger("Upload");
            var pkg = await db.Packages.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (pkg == null) return Results.NotFound();
            if (await db.PackageVersions.AnyAsync(v => v.PackageId == id && v.StoredFileName == "", ct))
                return Error("Это правило удаления, установщик в него загрузить нельзя. Создайте обычный пакет.");

            if (ctx.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                limit.MaxRequestBodySize = null;
            if (!ctx.Request.HasFormContentType) return Error("Ожидается multipart/form-data");
            var form = await ctx.Request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file == null || file.Length == 0) return Error("Файл не передан");

            var fields = FieldsFromForm(form);
            var fileName = Path.GetFileName(file.FileName);
            var type = fields.InstallerType ?? GuessType(fileName);

            string stored, sha;
            long size;
            await using (var s = file.OpenReadStream())
                (stored, sha, size) = await storage.SaveAsync(s, fileName, ct);

            var v = new PackageVersion
            {
                PackageId = id, Version = "", InstallerType = type, FileName = fileName, StoredFileName = stored,
                Sha256 = sha, Size = size, CreatedUtc = DateTime.UtcNow, CreatedBy = ctx.UserName(),
                DetectionType = type == InstallerType.Msi ? DetectionType.MsiProductCode : DetectionType.Registry,
            };
            ApplyFields(v, fields);

            if (type == InstallerType.Msi && MsiReader.TryRead(storage.GetPath(stored), log) is { } msi)
            {
                if (string.IsNullOrWhiteSpace(v.Version)) v.Version = msi.ProductVersion ?? "";
                if (string.IsNullOrWhiteSpace(v.DetectionProductCode)) v.DetectionProductCode = msi.ProductCode;
                if (string.IsNullOrWhiteSpace(v.DetectionDisplayName)) v.DetectionDisplayName = msi.ProductName;
            }

            if (Validate(v) is { } err)
            {
                storage.Delete(stored);
                return Error(err);
            }

            db.PackageVersions.Add(v);
            AddAudit(db, ctx, "version.create", $"{pkg.Name} {v.Version} ({fileName}, sha256 {sha})");
            await db.SaveChangesAsync(ct);
            push.PushAll(); // назначения "последняя версия" сразу получат обновление
            return Results.Ok(VersionDto(v));
        });

        g.MapPut("/versions/{id:int}", async (int id, VersionFields fields, HttpContext ctx, DeployDb db, StatePushQueue push, CancellationToken ct) =>
        {
            var v = await db.PackageVersions.Include(x => x.Package).FirstOrDefaultAsync(x => x.Id == id, ct);
            if (v == null) return Results.NotFound();
            ApplyFields(v, fields);
            if (Validate(v) is { } err) return Error(err);
            AddAudit(db, ctx, "version.update", $"{v.Package?.Name} {v.Version}");
            await db.SaveChangesAsync(ct);
            push.PushAll();
            return Results.Ok(VersionDto(v));
        });

        g.MapDelete("/versions/{id:int}", async (int id, HttpContext ctx, DeployDb db, PackageStorage storage, StatePushQueue push, CancellationToken ct) =>
        {
            var v = await db.PackageVersions.Include(x => x.Package).FirstOrDefaultAsync(x => x.Id == id, ct);
            if (v == null) return Results.NotFound();
            if (await db.Assignments.AnyAsync(a => a.PinnedVersionId == id, ct))
                return Error("Версия закреплена в назначениях — сначала измените их", 409);
            db.PackageVersions.Remove(v);
            AddAudit(db, ctx, "version.delete", $"{v.Package?.Name} {v.Version}");
            await db.SaveChangesAsync(ct);
            storage.Delete(v.StoredFileName);
            push.PushAll();
            return Results.Ok();
        });
    }

    private static object VersionDto(PackageVersion v) => new
    {
        v.Id, v.PackageId, v.Version, v.InstallerType, v.FileName, v.Sha256, v.Size, v.InstallArgs, v.UninstallCommand,
        v.SuccessExitCodes, v.TimeoutMinutes, v.DetectionType, v.DetectionProductCode, v.DetectionDisplayName,
        v.DetectionFilePath, v.DetectionScript, v.DetectionCheckVersion, v.Notes, v.CreatedUtc, v.CreatedBy, v.IsRetired,
        v.RemovalOnly,
    };

    private static InstallerType GuessType(string fileName) => Path.GetExtension(fileName).ToLowerInvariant() switch
    {
        ".msi" => InstallerType.Msi,
        ".zip" => InstallerType.Zip,
        _ => InstallerType.Exe,
    };

    private static VersionFields FieldsFromForm(IFormCollection f)
    {
        string? S(string k) => f.TryGetValue(k, out var v) && !string.IsNullOrEmpty(v.ToString()) ? v.ToString() : null;
        T? E<T>(string k) where T : struct, Enum => Enum.TryParse<T>(S(k), true, out var r) ? r : null;
        bool? B(string k) => S(k) is { } s ? s is "true" or "on" or "1" : null;
        int? I(string k) => int.TryParse(S(k), out var r) ? r : null;
        return new VersionFields(S("version"), E<InstallerType>("installerType"), S("installArgs"), S("uninstallCommand"),
            S("successExitCodes"), I("timeoutMinutes"), E<DetectionType>("detectionType"), S("detectionProductCode"),
            S("detectionDisplayName"), S("detectionFilePath"), S("detectionScript"), B("detectionCheckVersion"), S("notes"), null);
    }

    private static void ApplyFields(PackageVersion v, VersionFields f)
    {
        static string? N(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        if (f.Version != null) v.Version = f.Version.Trim();
        if (f.InstallerType is { } it) v.InstallerType = it;
        if (f.InstallArgs != null) v.InstallArgs = N(f.InstallArgs);
        if (f.UninstallCommand != null) v.UninstallCommand = N(f.UninstallCommand);
        if (f.SuccessExitCodes != null) v.SuccessExitCodes = f.SuccessExitCodes.Replace(" ", "");
        if (f.TimeoutMinutes is { } t) v.TimeoutMinutes = t;
        if (f.DetectionType is { } dt) v.DetectionType = dt;
        if (f.DetectionProductCode != null) v.DetectionProductCode = N(f.DetectionProductCode)?.ToUpperInvariant();
        if (f.DetectionDisplayName != null) v.DetectionDisplayName = N(f.DetectionDisplayName);
        if (f.DetectionFilePath != null) v.DetectionFilePath = N(f.DetectionFilePath);
        if (f.DetectionScript != null) v.DetectionScript = N(f.DetectionScript);
        if (f.DetectionCheckVersion is { } cv) v.DetectionCheckVersion = cv;
        if (f.Notes != null) v.Notes = N(f.Notes);
        if (f.IsRetired is { } r) v.IsRetired = r;
    }

    private static string? Validate(PackageVersion v)
    {
        if (string.IsNullOrWhiteSpace(v.Version) || v.Version.Length > 100) return "Укажите версию пакета";
        if (v.SuccessExitCodes.Split(',', StringSplitOptions.RemoveEmptyEntries).Any(c => !int.TryParse(c, out _)) ||
            string.IsNullOrEmpty(v.SuccessExitCodes))
            return "Коды успеха — список целых чисел через запятую, например 0,3010,1641";
        if (v.TimeoutMinutes is < 1 or > 1440) return "Таймаут — от 1 до 1440 минут";
        if (v.InstallerType == InstallerType.Msi && !v.FileName.EndsWith(".msi", StringComparison.OrdinalIgnoreCase))
            return "Для типа MSI нужен файл .msi";
        if (v.InstallerType == InstallerType.Zip && string.IsNullOrWhiteSpace(v.InstallArgs))
            return "Для ZIP укажите команду установки (выполняется в папке распакованного архива)";
        return v.DetectionType switch
        {
            DetectionType.MsiProductCode when v.DetectionProductCode == null || !GuidRegex().IsMatch(v.DetectionProductCode)
                => "Укажите ProductCode в формате {XXXXXXXX-XXXX-XXXX-XXXX-XXXXXXXXXXXX}",
            DetectionType.Registry when string.IsNullOrWhiteSpace(v.DetectionDisplayName)
                => "Укажите DisplayName (можно с маской *) для обнаружения",
            DetectionType.File when string.IsNullOrWhiteSpace(v.DetectionFilePath)
                => "Укажите путь к файлу для обнаружения",
            DetectionType.Script when string.IsNullOrWhiteSpace(v.DetectionScript)
                => "Укажите PowerShell-скрипт обнаружения",
            _ => null,
        };
    }

    // ---------------------------------------------------------------- назначения

    private static void MapAssignments(RouteGroupBuilder g)
    {
        g.MapGet("/assignments", async (DeployDb db, CancellationToken ct) =>
        {
            var packages = await db.Packages.AsNoTracking().ToDictionaryAsync(p => p.Id, p => p.Name, ct);
            var versions = await db.PackageVersions.AsNoTracking().ToDictionaryAsync(v => v.Id, v => v.Version, ct);
            var list = await db.Assignments.AsNoTracking().ToListAsync(ct);
            return Results.Ok(list
                .OrderBy(a => packages.GetValueOrDefault(a.PackageId), StringComparer.CurrentCultureIgnoreCase)
                .ThenByDescending(a => DesiredStateCalculator.Specificity(a.TargetType))
                .Select(a => new
                {
                    a.Id, a.PackageId, packageName = packages.GetValueOrDefault(a.PackageId), a.TargetType, a.TargetValue,
                    a.TargetDisplay, a.Intent, a.PinnedVersionId,
                    pinnedVersion = a.PinnedVersionId is { } pv ? versions.GetValueOrDefault(pv) : null,
                    a.Enabled, a.CreatedUtc, a.CreatedBy,
                }));
        });

        g.MapPost("/assignments", async (AssignmentRequest req, HttpContext ctx, DeployDb db, StatePushQueue push, CancellationToken ct) =>
        {
            var pkg = await db.Packages.FirstOrDefaultAsync(p => p.Id == req.PackageId, ct);
            if (pkg == null) return Error("Пакет не найден");
            if (req.Intent == AssignmentIntent.Install && await IsRemovalRuleAsync(db, pkg.Id, ct))
                return Error("Это правило удаления: его можно назначить только на удаление");
            var (value, display, targetError) = await ResolveTargetAsync(db, req.TargetType, req.TargetValue, req.TargetDisplay, ct);
            if (targetError != null) return Error(targetError);

            if (req.PinnedVersionId is { } pin && !await db.PackageVersions.AnyAsync(v => v.Id == pin && v.PackageId == pkg.Id, ct))
                return Error("Закреплённая версия не принадлежит пакету");
            if (await db.Assignments.AnyAsync(a => a.PackageId == pkg.Id && a.TargetType == req.TargetType && a.TargetValue == value, ct))
                return Error("Такое назначение уже есть — измените существующее", 409);

            var a = new Assignment
            {
                PackageId = pkg.Id, TargetType = req.TargetType, TargetValue = value, TargetDisplay = display,
                Intent = req.Intent, PinnedVersionId = req.PinnedVersionId, Enabled = true,
                CreatedUtc = DateTime.UtcNow, CreatedBy = ctx.UserName(),
            };
            db.Assignments.Add(a);
            AddAudit(db, ctx, "assignment.create", $"{pkg.Name}: {req.Intent} → {req.TargetType} {display}");
            await db.SaveChangesAsync(ct);
            push.PushAll();
            return Results.Ok(new { a.Id });
        });

        g.MapPut("/assignments/{id:int}", async (int id, AssignmentUpdate req, HttpContext ctx, DeployDb db, StatePushQueue push, CancellationToken ct) =>
        {
            var a = await db.Assignments.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (a == null) return Results.NotFound();
            if (req.Intent == AssignmentIntent.Install && await IsRemovalRuleAsync(db, a.PackageId, ct))
                return Error("Это правило удаления: его можно назначить только на удаление");
            if (req.Enabled is { } en) a.Enabled = en;
            if (req.Intent is { } it) a.Intent = it;
            if (req.ClearPin) a.PinnedVersionId = null;
            else if (req.PinnedVersionId is { } pin)
            {
                if (!await db.PackageVersions.AnyAsync(v => v.Id == pin && v.PackageId == a.PackageId, ct))
                    return Error("Версия не принадлежит пакету");
                a.PinnedVersionId = pin;
            }
            AddAudit(db, ctx, "assignment.update", $"#{id} {a.TargetDisplay}: enabled={a.Enabled}, intent={a.Intent}, pin={a.PinnedVersionId}");
            await db.SaveChangesAsync(ct);
            push.PushAll();
            return Results.Ok();
        });

        g.MapDelete("/assignments/{id:int}", async (int id, HttpContext ctx, DeployDb db, StatePushQueue push, CancellationToken ct) =>
        {
            var a = await db.Assignments.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (a == null) return Results.NotFound();
            db.Assignments.Remove(a);
            AddAudit(db, ctx, "assignment.delete", $"#{id} {a.Intent} → {a.TargetType} {a.TargetDisplay}");
            await db.SaveChangesAsync(ct);
            push.PushAll();
            return Results.Ok();
        });

        // Удаление любой программы: правило «найти по DisplayName и удалить» + назначение на удаление.
        g.MapPost("/removals", async (RemovalRequest req, HttpContext ctx, DeployDb db, StatePushQueue push, CancellationToken ct) =>
        {
            var pattern = req.Name?.Trim() ?? "";
            if (pattern.Length is 0 or > 300) return Error("Укажите название программы (до 300 символов)");
            if (pattern.Replace("*", "").Replace("?", "").Trim().Length < 3)
                return Error("Маска слишком общая: в названии должно быть хотя бы 3 обычных символа");
            var command = string.IsNullOrWhiteSpace(req.UninstallCommand) ? null : req.UninstallCommand.Trim();
            var (value, display, targetError) = await ResolveTargetAsync(db, req.TargetType, req.TargetValue, req.TargetDisplay, ct);
            if (targetError != null) return Error(targetError);

            // То же правило (та же маска и команда) используем повторно, чтобы не плодить пакеты.
            var rule = await db.PackageVersions
                .Where(v => v.StoredFileName == "" && v.DetectionDisplayName == pattern && v.UninstallCommand == command)
                .OrderBy(v => v.Id).FirstOrDefaultAsync(ct);
            Package pkg;
            if (rule != null)
            {
                pkg = await db.Packages.FirstAsync(p => p.Id == rule.PackageId, ct);
            }
            else
            {
                var name = "Удаление: " + pattern;
                for (var n = 2; await db.Packages.AnyAsync(p => p.Name == name, ct); n++) name = $"Удаление: {pattern} ({n})";
                pkg = new Package { Name = name, Description = "Удаляет программу, найденную по названию, в том числе установленную не через агент", CreatedUtc = DateTime.UtcNow };
                pkg.Versions.Add(new PackageVersion
                {
                    Version = "любая", InstallerType = InstallerType.Exe, FileName = "", StoredFileName = "", Sha256 = "", Size = 0,
                    UninstallCommand = command, TimeoutMinutes = 30,
                    DetectionType = DetectionType.Registry, DetectionDisplayName = pattern, DetectionCheckVersion = false,
                    CreatedUtc = DateTime.UtcNow, CreatedBy = ctx.UserName(),
                });
                db.Packages.Add(pkg);
                AddAudit(db, ctx, "removal.create", $"{pkg.Name}" + (command != null ? $", команда: {command}" : ""));
                await db.SaveChangesAsync(ct);
            }

            var a = await db.Assignments.FirstOrDefaultAsync(x => x.PackageId == pkg.Id && x.TargetType == req.TargetType && x.TargetValue == value, ct);
            if (a == null)
            {
                a = new Assignment
                {
                    PackageId = pkg.Id, TargetType = req.TargetType, TargetValue = value, TargetDisplay = display,
                    Intent = AssignmentIntent.Uninstall, Enabled = true, CreatedUtc = DateTime.UtcNow, CreatedBy = ctx.UserName(),
                };
                db.Assignments.Add(a);
            }
            a.Intent = AssignmentIntent.Uninstall;
            a.Enabled = true;
            AddAudit(db, ctx, "assignment.create", $"{pkg.Name}: Uninstall → {req.TargetType} {display}");
            await db.SaveChangesAsync(ct);
            push.PushAll();
            return Results.Ok(new { packageId = pkg.Id, assignmentId = a.Id, packageName = pkg.Name });
        });
    }

    private static Task<bool> IsRemovalRuleAsync(DeployDb db, int packageId, CancellationToken ct) =>
        db.PackageVersions.AnyAsync(v => v.PackageId == packageId && v.StoredFileName == "", ct);

    private static async Task<(string Value, string Display, string? Error)> ResolveTargetAsync(
        DeployDb db, TargetType type, string? rawValue, string? rawDisplay, CancellationToken ct)
    {
        var value = rawValue?.Trim() ?? "";
        var named = string.IsNullOrWhiteSpace(rawDisplay) ? null : rawDisplay.Trim();
        switch (type)
        {
            case TargetType.All:
                return ("", "Все устройства", null);
            case TargetType.Device:
                if (!int.TryParse(value, out var did) || await db.Devices.FirstOrDefaultAsync(d => d.Id == did, ct) is not { } dev)
                    return ("", "", "Устройство не найдено");
                return (value, dev.Name, null);
            case TargetType.Collection:
                if (!int.TryParse(value, out var cid) || await db.Collections.FirstOrDefaultAsync(c => c.Id == cid, ct) is not { } col)
                    return ("", "", "Коллекция не найдена");
                return (value, col.Name, null);
            case TargetType.AdGroup:
                try { value = new SecurityIdentifier(value).Value; }
                catch { return ("", "", "Укажите SID группы AD (выберите группу из поиска)"); }
                return (value, named ?? value, null);
            case TargetType.OrganizationalUnit:
                if (!value.Contains("DC=", StringComparison.OrdinalIgnoreCase))
                    return ("", "", "Укажите distinguishedName OU, например OU=Workstations,DC=corp,DC=local");
                return (value, named ?? value, null);
            default:
                return ("", "", "Неизвестный тип цели");
        }
    }

    // ---------------------------------------------------------------- коллекции

    private static void MapCollections(RouteGroupBuilder g)
    {
        g.MapGet("/collections", async (DeployDb db, CancellationToken ct) =>
        {
            var members = await db.CollectionMembers.AsNoTracking().ToListAsync(ct);
            var devices = await db.Devices.AsNoTracking().ToDictionaryAsync(d => d.Id, d => d.Name, ct);
            var cols = await db.Collections.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);
            return Results.Ok(cols.Select(c => new
            {
                c.Id, c.Name, c.Description, c.CreatedUtc,
                members = members.Where(m => m.CollectionId == c.Id)
                    .Select(m => new { id = m.DeviceId, name = devices.GetValueOrDefault(m.DeviceId) })
                    .OrderBy(m => m.name),
            }));
        });

        g.MapPost("/collections", async (CollectionRequest req, HttpContext ctx, DeployDb db, CancellationToken ct) =>
        {
            var name = req.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 200) return Error("Укажите имя коллекции");
            if (await db.Collections.AnyAsync(c => c.Name == name, ct)) return Error("Коллекция с таким именем уже есть", 409);
            var c = new Collection { Name = name, Description = req.Description?.Trim(), CreatedUtc = DateTime.UtcNow };
            db.Collections.Add(c);
            AddAudit(db, ctx, "collection.create", name);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { c.Id });
        });

        g.MapPut("/collections/{id:int}", async (int id, CollectionRequest req, HttpContext ctx, DeployDb db, StatePushQueue push, CancellationToken ct) =>
        {
            var c = await db.Collections.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (c == null) return Results.NotFound();
            var name = req.Name?.Trim();
            if (string.IsNullOrEmpty(name)) return Error("Укажите имя коллекции");
            if (await db.Collections.AnyAsync(x => x.Name == name && x.Id != id, ct)) return Error("Коллекция с таким именем уже есть", 409);
            c.Name = name;
            c.Description = req.Description?.Trim();
            await db.Assignments.Where(a => a.TargetType == TargetType.Collection && a.TargetValue == id.ToString())
                .ExecuteUpdateAsync(s => s.SetProperty(a => a.TargetDisplay, name), ct);
            AddAudit(db, ctx, "collection.update", name);
            await db.SaveChangesAsync(ct);
            return Results.Ok();
        });

        g.MapDelete("/collections/{id:int}", async (int id, HttpContext ctx, DeployDb db, StatePushQueue push, CancellationToken ct) =>
        {
            var c = await db.Collections.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (c == null) return Results.NotFound();
            db.Collections.Remove(c);
            db.Assignments.RemoveRange(db.Assignments.Where(a => a.TargetType == TargetType.Collection && a.TargetValue == id.ToString()));
            foreach (var r in await db.AgentReleases.Where(r => r.CollectionId == id).ToListAsync(ct))
            {
                r.CollectionId = null;
                r.Rollout = AgentRollout.Off;
            }
            AddAudit(db, ctx, "collection.delete", c.Name);
            await db.SaveChangesAsync(ct);
            push.PushAll();
            return Results.Ok();
        });

        g.MapPost("/collections/{id:int}/members", async (int id, MembersRequest req, HttpContext ctx, DeployDb db, StatePushQueue push, CancellationToken ct) =>
        {
            var c = await db.Collections.FirstOrDefaultAsync(x => x.Id == id, ct);
            if (c == null) return Results.NotFound();
            var existing = await db.CollectionMembers.Where(m => m.CollectionId == id).Select(m => m.DeviceId).ToListAsync(ct);
            var valid = await db.Devices.Where(d => req.DeviceIds.Contains(d.Id)).Select(d => d.Id).ToListAsync(ct);
            var added = valid.Except(existing).ToList();
            db.CollectionMembers.AddRange(added.Select(d => new CollectionMember { CollectionId = id, DeviceId = d }));
            AddAudit(db, ctx, "collection.members.add", $"{c.Name}: +{added.Count}");
            await db.SaveChangesAsync(ct);
            added.ForEach(push.PushDevice);
            return Results.Ok(new { added = added.Count });
        });

        g.MapDelete("/collections/{id:int}/members/{deviceId:int}", async (int id, int deviceId, HttpContext ctx, DeployDb db, StatePushQueue push, CancellationToken ct) =>
        {
            var m = await db.CollectionMembers.FirstOrDefaultAsync(x => x.CollectionId == id && x.DeviceId == deviceId, ct);
            if (m == null) return Results.NotFound();
            db.CollectionMembers.Remove(m);
            AddAudit(db, ctx, "collection.members.remove", $"collection #{id}, device #{deviceId}");
            await db.SaveChangesAsync(ct);
            push.PushDevice(deviceId);
            return Results.Ok();
        });
    }

    // ---------------------------------------------------------------- отчёты

    private static void MapReports(RouteGroupBuilder g)
    {
        g.MapGet("/software", async (string? q, DeployDb db, CancellationToken ct) =>
        {
            var query = db.InstalledSoftware.AsNoTracking();
            if (!string.IsNullOrWhiteSpace(q)) query = query.Where(s => EF.Functions.Like(s.Name, "%" + q.Trim() + "%"));
            var rows = await query.GroupBy(s => new { s.Name, s.Version, s.Publisher })
                .Select(x => new { x.Key.Name, x.Key.Version, x.Key.Publisher, Devices = x.Select(s => s.DeviceId).Distinct().Count() })
                .OrderBy(x => x.Name).ThenBy(x => x.Version).Take(1000).ToListAsync(ct);
            return Results.Ok(rows);
        });

        g.MapGet("/software/devices", async (string name, string? version, DeployDb db, AgentConnections conns, CancellationToken ct) =>
        {
            var query = db.InstalledSoftware.AsNoTracking().Where(s => s.Name == name);
            query = version == null ? query.Where(s => s.Version == null) : query.Where(s => s.Version == version);
            var ids = await query.Select(s => s.DeviceId).Distinct().ToListAsync(ct);
            var devices = await db.Devices.AsNoTracking().Where(d => ids.Contains(d.Id)).OrderBy(d => d.Name)
                .Select(d => new { d.Id, d.Name, d.LastSeenUtc }).ToListAsync(ct);
            return Results.Ok(devices.Select(d => new { d.Id, d.Name, d.LastSeenUtc, online = conns.IsOnline(d.Id) }));
        });

        g.MapGet("/logs", async (int? deviceId, int? packageId, int? take, DeployDb db, CancellationToken ct) =>
        {
            var q = db.DeploymentLogs.AsNoTracking();
            if (deviceId is { } d) q = q.Where(l => l.DeviceId == d);
            if (packageId is { } p) q = q.Where(l => l.PackageId == p);
            var logs = await q.OrderByDescending(l => l.Id).Take(Math.Clamp(take ?? 300, 1, 5000)).ToListAsync(ct);
            var devices = await db.Devices.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, ct);
            var packages = await db.Packages.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, ct);
            var versions = await db.PackageVersions.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Version, ct);
            return Results.Ok(logs.Select(l => new
            {
                l.TimeUtc, l.DeviceId, deviceName = devices.GetValueOrDefault(l.DeviceId), l.PackageId,
                packageName = packages.GetValueOrDefault(l.PackageId), version = versions.GetValueOrDefault(l.VersionId),
                l.State, l.ExitCode, l.Message,
            }));
        });

        g.MapGet("/inventory-events", async (int? deviceId, int? take, DeployDb db, CancellationToken ct) =>
        {
            var q = db.InventoryEvents.AsNoTracking();
            if (deviceId is { } d) q = q.Where(e => e.DeviceId == d);
            var events = await q.OrderByDescending(e => e.Id).Take(Math.Clamp(take ?? 300, 1, 5000)).ToListAsync(ct);
            var devices = await db.Devices.AsNoTracking().ToDictionaryAsync(x => x.Id, x => x.Name, ct);
            return Results.Ok(events.Select(e => new
            {
                e.TimeUtc, e.DeviceId, deviceName = devices.GetValueOrDefault(e.DeviceId), e.Kind, e.Name, e.OldVersion, e.NewVersion, e.Publisher,
            }));
        });

        g.MapGet("/audit", async (int? take, DeployDb db, CancellationToken ct) =>
            Results.Ok(await db.Audit.AsNoTracking().OrderByDescending(a => a.Id).Take(Math.Clamp(take ?? 300, 1, 5000)).ToListAsync(ct)));
    }
}

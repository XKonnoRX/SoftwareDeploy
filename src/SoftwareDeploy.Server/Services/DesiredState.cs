using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using SoftwareDeploy.Server.Data;
using SoftwareDeploy.Server.Endpoints;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Server.Services;

public sealed record ResolvedItem(Assignment Winner, Package Package, PackageVersion Version)
{
    public AssignmentIntent Intent => Winner.Intent;
}

/// <summary>
/// Вычисляет, какие пакеты должны быть (или не быть) на устройстве.
/// Правило конфликтов: для каждого пакета побеждает самое конкретное назначение
/// (Устройство &gt; Коллекция &gt; Группа AD = OU &gt; Все). При равенстве побеждает "Удалить".
/// </summary>
public sealed class DesiredStateCalculator
{
    private readonly List<Assignment> _assignments;
    private readonly Dictionary<int, Package> _packages;
    private readonly Dictionary<int, PackageVersion> _versionsById;
    private readonly Dictionary<int, PackageVersion> _latestByPackage;
    private readonly Dictionary<int, HashSet<int>> _collectionsByDevice;

    private DesiredStateCalculator(List<Assignment> a, List<Package> p, List<PackageVersion> v, List<CollectionMember> m)
    {
        _assignments = a;
        _packages = p.ToDictionary(x => x.Id);
        _versionsById = v.ToDictionary(x => x.Id);
        _latestByPackage = v.Where(x => !x.IsRetired)
            .GroupBy(x => x.PackageId)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(x => x.Id).First());
        _collectionsByDevice = m.GroupBy(x => x.DeviceId).ToDictionary(g => g.Key, g => g.Select(x => x.CollectionId).ToHashSet());
    }

    public static async Task<DesiredStateCalculator> LoadAsync(DeployDb db, CancellationToken ct = default)
    {
        var a = await db.Assignments.AsNoTracking().Where(x => x.Enabled).ToListAsync(ct);
        var p = await db.Packages.AsNoTracking().ToListAsync(ct);
        var v = await db.PackageVersions.AsNoTracking().ToListAsync(ct);
        var m = await db.CollectionMembers.AsNoTracking().ToListAsync(ct);
        return new DesiredStateCalculator(a, p, v, m);
    }

    public static int Specificity(TargetType t) => t switch
    {
        TargetType.Device => 4,
        TargetType.Collection => 3,
        TargetType.AdGroup => 2,
        TargetType.OrganizationalUnit => 2,
        _ => 1,
    };

    public bool Matches(Assignment a, Device d, HashSet<string> groups, HashSet<int>? collections) => a.TargetType switch
    {
        TargetType.All => true,
        TargetType.Device => a.TargetValue == d.Id.ToString(),
        TargetType.AdGroup => groups.Contains(a.TargetValue),
        TargetType.OrganizationalUnit => d.DistinguishedName != null &&
            d.DistinguishedName.EndsWith("," + a.TargetValue, StringComparison.OrdinalIgnoreCase),
        TargetType.Collection => collections != null && int.TryParse(a.TargetValue, out var cid) && collections.Contains(cid),
        _ => false,
    };

    public List<ResolvedItem> Resolve(Device d)
    {
        var groups = d.GetGroupSids();
        _collectionsByDevice.TryGetValue(d.Id, out var cols);

        var result = new List<ResolvedItem>();
        foreach (var g in _assignments.Where(a => Matches(a, d, groups, cols)).GroupBy(a => a.PackageId))
        {
            var winner = g.OrderByDescending(a => Specificity(a.TargetType))
                          .ThenByDescending(a => a.Intent == AssignmentIntent.Uninstall)
                          .ThenBy(a => a.Id)
                          .First();
            if (!_packages.TryGetValue(winner.PackageId, out var pkg)) continue;

            PackageVersion? ver = null;
            if (winner.PinnedVersionId is { } pin) _versionsById.TryGetValue(pin, out ver);
            ver ??= _latestByPackage.GetValueOrDefault(winner.PackageId);
            if (ver == null) continue;

            result.Add(new ResolvedItem(winner, pkg, ver));
        }

        // Сначала удаления, потом установки; внутри — по имени.
        return result.OrderBy(r => r.Intent == AssignmentIntent.Install)
                     .ThenBy(r => r.Package.Name, StringComparer.CurrentCultureIgnoreCase)
                     .ToList();
    }

    public static DesiredPackage ToContract(ResolvedItem r)
    {
        var v = r.Version;
        return new DesiredPackage(
            r.Package.Id, r.Package.Name, v.Id, v.Version, r.Intent, v.InstallerType,
            v.FileName, v.Sha256, v.Size, v.InstallArgs, v.UninstallCommand, v.SuccessExitCodes, v.TimeoutMinutes,
            new DetectionRule(v.DetectionType, v.DetectionProductCode, v.DetectionDisplayName, v.DetectionFilePath,
                v.DetectionScript, v.DetectionCheckVersion));
    }

    public DesiredState BuildState(Device d) =>
        new(DateTime.UtcNow, Resolve(d).Select(ToContract).ToList());
}

public static class Compliance
{
    /// <summary>Эффективное состояние назначенного пакета на устройстве с учётом версии.</summary>
    public static DeploymentState Effective(ResolvedItem item, DeploymentStatus? st)
    {
        if (st == null) return DeploymentState.Pending;
        if (item.Intent == AssignmentIntent.Install)
        {
            if (st.VersionId != item.Version.Id) return DeploymentState.Pending; // обновление ещё не применено
            return st.State == DeploymentState.Removed ? DeploymentState.Pending : st.State;
        }
        return st.State switch
        {
            DeploymentState.Removed or DeploymentState.Failed or DeploymentState.Uninstalling => st.State,
            _ => DeploymentState.Pending,
        };
    }

    public static bool IsCompliant(ResolvedItem item, DeploymentState s) =>
        item.Intent == AssignmentIntent.Install ? s == DeploymentState.Installed : s == DeploymentState.Removed;
}

/// <summary>
/// Очередь "протолкнуть желаемое состояние": изменения назначений, версий, коллекций и групп AD
/// собираются за ~0.5 с и рассылаются онлайн-агентам.
/// </summary>
public sealed class StatePushQueue(IServiceScopeFactory scopes, AgentConnections connections,
    Microsoft.Extensions.Options.IOptions<DeployOptions> options, ILogger<StatePushQueue> log) : BackgroundService
{
    private readonly Channel<int?> _queue = Channel.CreateUnbounded<int?>();

    public void PushAll() => _queue.Writer.TryWrite(null);
    public void PushDevice(int deviceId) => _queue.Writer.TryWrite(deviceId);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (await _queue.Reader.WaitToReadAsync(ct))
        {
            await Task.Delay(500, ct);
            var all = false;
            var ids = new HashSet<int>();
            while (_queue.Reader.TryRead(out var item))
            {
                if (item is { } id) ids.Add(id); else all = true;
            }

            var online = connections.OnlineDeviceIds;
            var targets = all ? online.ToHashSet() : ids.Where(connections.IsOnline).ToHashSet();
            if (targets.Count == 0) continue;

            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<DeployDb>();
                var calc = await DesiredStateCalculator.LoadAsync(db, ct);
                var devices = await db.Devices.AsNoTracking().Where(d => targets.Contains(d.Id)).ToListAsync(ct);
                var releases = await AgentReleaseSelector.LoadAsync(db, options.Value, ct);
                foreach (var d in devices)
                {
                    connections.Send(d.Id, SseMessage.Json(SseEvents.DesiredState, calc.BuildState(d)));
                    connections.Send(d.Id, SseMessage.Json(SseEvents.AgentUpdate, releases.MessageFor(d.Id)));
                }
                log.LogInformation("Желаемое состояние отправлено на {Count} устройств", devices.Count);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogError(ex, "Ошибка рассылки желаемого состояния");
            }
        }
    }
}

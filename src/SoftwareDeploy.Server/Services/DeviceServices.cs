using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SoftwareDeploy.Server.Data;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Server.Services;

/// <summary>Регистрация устройств и синхронизация их атрибутов из AD.</summary>
public sealed class DeviceRegistry(IDirectoryService directory, ILogger<DeviceRegistry> log)
{
    private readonly SemaphoreSlim _createLock = new(1, 1);

    public async Task<Device> TouchAsync(DeployDb db, string name, string? domain, string? ip, CancellationToken ct)
    {
        name = name.ToUpperInvariant();
        var device = await db.Devices.FirstOrDefaultAsync(d => d.Name == name, ct);
        if (device == null)
        {
            await _createLock.WaitAsync(ct);
            try
            {
                device = await db.Devices.FirstOrDefaultAsync(d => d.Name == name, ct);
                if (device == null)
                {
                    device = new Device { Name = name, FirstSeenUtc = DateTime.UtcNow };
                    db.Devices.Add(device);
                    await db.SaveChangesAsync(ct);
                    log.LogInformation("Новое устройство {Name}", name);
                }
            }
            finally { _createLock.Release(); }
        }

        device.Domain = domain ?? device.Domain;
        device.LastIp = ip ?? device.LastIp;
        device.LastSeenUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return device;
    }

    /// <returns>true, если изменились группы или OU (нужно пересчитать желаемое состояние).</returns>
    public async Task<bool> RefreshDirectoryAsync(DeployDb db, Device device, CancellationToken ct)
    {
        if (!directory.Enabled) return false;
        ComputerDirectoryInfo? info;
        try
        {
            info = await directory.GetComputerAsync(device.Name, ct);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Не удалось прочитать {Name} из AD", device.Name);
            return false;
        }
        if (info == null)
        {
            log.LogWarning("Компьютер {Name} не найден в AD", device.Name);
            return false;
        }

        var groups = string.Join(';', info.GroupSids.OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        var changed = !string.Equals(groups, device.GroupSids, StringComparison.OrdinalIgnoreCase)
                      || !string.Equals(info.DistinguishedName, device.DistinguishedName, StringComparison.OrdinalIgnoreCase);

        device.GroupSids = groups;
        device.DistinguishedName = info.DistinguishedName;
        device.Sid = info.Sid;
        device.DnsName = info.DnsName ?? device.DnsName;
        device.DirectoryRefreshedUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);

        if (changed) log.LogInformation("Изменились группы/OU устройства {Name}", device.Name);
        return changed;
    }
}

/// <summary>Периодически перечитывает группы AD онлайн-устройств и сразу толкает новое состояние при изменениях.</summary>
public sealed class DirectoryRefreshService(
    IServiceScopeFactory scopes,
    AgentConnections connections,
    StatePushQueue push,
    IDirectoryService directory,
    IOptions<DeployOptions> options,
    ILogger<DirectoryRefreshService> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!directory.Enabled) return;
        var interval = TimeSpan.FromSeconds(Math.Max(15, options.Value.ActiveDirectory.RefreshIntervalSeconds));
        using var timer = new PeriodicTimer(interval);
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                var ids = connections.OnlineDeviceIds;
                if (ids.Count == 0) continue;
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<DeployDb>();
                var registry = scope.ServiceProvider.GetRequiredService<DeviceRegistry>();
                var devices = await db.Devices.Where(d => ids.Contains(d.Id)).ToListAsync(ct);
                foreach (var d in devices)
                {
                    if (await registry.RefreshDirectoryAsync(db, d, ct)) push.PushDevice(d.Id);
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogError(ex, "Ошибка обновления данных AD");
            }
        }
    }
}

/// <summary>Принимает снимок установленного ПО и пишет историю изменений (установлено/обновлено/удалено).</summary>
public sealed class InventoryService(AdminEvents events)
{
    public async Task<int> ApplySnapshotAsync(DeployDb db, Device device, IReadOnlyList<InstalledApp> apps, CancellationToken ct)
    {
        var existing = await db.InstalledSoftware.Where(s => s.DeviceId == device.Id).ToListAsync(ct);
        var oldByKey = existing.GroupBy(s => s.Key, StringComparer.OrdinalIgnoreCase)
                               .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var newByKey = apps.Where(a => !string.IsNullOrWhiteSpace(a.Key) && !string.IsNullOrWhiteSpace(a.Name))
                           .GroupBy(a => a.Key, StringComparer.OrdinalIgnoreCase)
                           .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var now = DateTime.UtcNow;
        var changes = new List<InventoryEvent>();

        foreach (var (key, app) in newByKey)
        {
            if (oldByKey.TryGetValue(key, out var old))
            {
                if (!string.Equals(old.Version, app.Version, StringComparison.OrdinalIgnoreCase) || old.Name != app.Name)
                {
                    changes.Add(new InventoryEvent
                    {
                        DeviceId = device.Id, TimeUtc = now, Kind = InventoryChangeKind.Updated,
                        Name = app.Name, OldVersion = old.Version, NewVersion = app.Version, Publisher = app.Publisher,
                    });
                }
                old.Name = app.Name;
                old.Version = app.Version;
                old.Publisher = app.Publisher;
                old.InstallDate = app.InstallDate;
                old.Scope = app.Scope;
            }
            else
            {
                db.InstalledSoftware.Add(new InstalledSoftware
                {
                    DeviceId = device.Id, Key = key, Name = app.Name, Version = app.Version,
                    Publisher = app.Publisher, InstallDate = app.InstallDate, Scope = app.Scope,
                });
                changes.Add(new InventoryEvent
                {
                    DeviceId = device.Id, TimeUtc = now, Kind = InventoryChangeKind.Installed,
                    Name = app.Name, NewVersion = app.Version, Publisher = app.Publisher,
                });
            }
        }

        foreach (var s in existing)
        {
            if (newByKey.ContainsKey(s.Key) && oldByKey[s.Key] == s) continue;
            db.InstalledSoftware.Remove(s);
            if (!newByKey.ContainsKey(s.Key))
            {
                changes.Add(new InventoryEvent
                {
                    DeviceId = device.Id, TimeUtc = now, Kind = InventoryChangeKind.Removed,
                    Name = s.Name, OldVersion = s.Version, Publisher = s.Publisher,
                });
            }
        }

        // Первый снимок — это точка отсчёта, а не "установка" всего подряд.
        var isBaseline = !device.InventoryBaselined;
        if (!isBaseline) db.InventoryEvents.AddRange(changes);
        device.InventoryBaselined = true;
        device.InventoryUpdatedUtc = now;
        await db.SaveChangesAsync(ct);

        if (isBaseline) return 0;
        foreach (var c in changes)
        {
            events.Publish("inventory", new
            {
                deviceId = device.Id, deviceName = device.Name, kind = c.Kind.ToString(),
                name = c.Name, oldVersion = c.OldVersion, newVersion = c.NewVersion, timeUtc = c.TimeUtc,
            });
        }
        return changes.Count;
    }
}

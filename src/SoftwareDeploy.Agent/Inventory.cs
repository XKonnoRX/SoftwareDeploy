using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Agent;

/// <summary>Запись из ветки Uninstall (то, что видно в "Программы и компоненты").</summary>
public sealed record UninstallEntry(
    string KeyName,
    string Scope,
    string? DisplayName,
    string? DisplayVersion,
    string? Publisher,
    string? InstallDate,
    string? UninstallString,
    string? QuietUninstallString,
    bool WindowsInstaller,
    bool SystemComponent,
    bool IsUpdate);

public static class InventoryScanner
{
    public const string UninstallPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";

    /// <summary>Все записи Uninstall: HKLM (64 и 32 бит) и загруженные профили пользователей.</summary>
    public static List<UninstallEntry> ReadAll()
    {
        var list = new List<UninstallEntry>();
        ReadHive(list, RegistryHive.LocalMachine, RegistryView.Registry64, UninstallPath, "x64");
        if (Environment.Is64BitOperatingSystem)
            ReadHive(list, RegistryHive.LocalMachine, RegistryView.Registry32, UninstallPath, "x86");

        try
        {
            using var users = RegistryKey.OpenBaseKey(RegistryHive.Users, RegistryView.Registry64);
            foreach (var sid in users.GetSubKeyNames())
            {
                if (!sid.StartsWith("S-1-5-21-") || sid.EndsWith("_Classes")) continue;
                ReadHive(list, RegistryHive.Users, RegistryView.Registry64, sid + "\\" + UninstallPath, "user:" + sid);
            }
        }
        catch (Exception) { /* профили недоступны — пропускаем */ }

        return list;
    }

    /// <summary>Инвентарь для сервера — фильтр как у "Программы и компоненты".</summary>
    public static List<InstalledApp> ToInventory(IEnumerable<UninstallEntry> entries) => entries
        .Where(e => !string.IsNullOrWhiteSpace(e.DisplayName) && !e.SystemComponent && !e.IsUpdate)
        .Select(e => new InstalledApp(e.Scope + "|" + e.KeyName, e.DisplayName!.Trim(), e.DisplayVersion?.Trim(),
            e.Publisher?.Trim(), e.InstallDate, e.Scope))
        .OrderBy(a => a.Key, StringComparer.OrdinalIgnoreCase)
        .ToList();

    private static void ReadHive(List<UninstallEntry> list, RegistryHive hive, RegistryView view, string path, string scope)
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(hive, view);
            using var key = root.OpenSubKey(path, false);
            if (key == null) return;
            foreach (var name in key.GetSubKeyNames())
            {
                try
                {
                    using var sub = key.OpenSubKey(name, false);
                    if (sub == null) continue;
                    var releaseType = sub.GetValue("ReleaseType") as string;
                    list.Add(new UninstallEntry(
                        name, scope,
                        sub.GetValue("DisplayName") as string,
                        sub.GetValue("DisplayVersion") as string,
                        sub.GetValue("Publisher") as string,
                        sub.GetValue("InstallDate") as string,
                        sub.GetValue("UninstallString") as string,
                        sub.GetValue("QuietUninstallString") as string,
                        sub.GetValue("WindowsInstaller") is int wi && wi == 1,
                        sub.GetValue("SystemComponent") is int sc && sc == 1,
                        sub.GetValue("ParentKeyName") != null ||
                        releaseType is "Update" or "Hotfix" or "Security Update"));
                }
                catch (Exception) { /* битая запись — пропускаем */ }
            }
        }
        catch (Exception) { }
    }
}

/// <summary>
/// Мгновенное отслеживание установок/удалений: подписка на изменения веток Uninstall
/// (RegNotifyChangeKeyValue). Любая установка — нашим агентом, пользователем, другим
/// средством — видна на сервере через несколько секунд.
/// </summary>
public sealed class InventoryMonitor(ServerClient client, IOptions<AgentOptions> options, ILogger<InventoryMonitor> log)
{
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private string? _sentHash;
    private volatile bool _forceSend = true;

    public void RequestRescan() => _signal.Writer.TryWrite(true);

    /// <summary>После переподключения отправить инвентарь заново, даже если не менялся.</summary>
    public void ForceSend()
    {
        _forceSend = true;
        RequestRescan();
    }

    public Task RunAsync(CancellationToken ct)
    {
        var watchers = new List<Task>
        {
            WatchAsync(RegistryHive.LocalMachine, RegistryView.Registry64, InventoryScanner.UninstallPath, ct),
        };
        if (Environment.Is64BitOperatingSystem)
            watchers.Add(WatchAsync(RegistryHive.LocalMachine, RegistryView.Registry32, InventoryScanner.UninstallPath, ct));
        watchers.Add(LoopAsync(ct));
        return Task.WhenAll(watchers);
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var interval = TimeSpan.FromMinutes(Math.Max(1, options.Value.InventoryIntervalMinutes));
        while (!ct.IsCancellationRequested)
        {
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                wait.CancelAfter(interval);
                try { await _signal.Reader.ReadAsync(wait.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }

            // Установщики пишут реестр пачками — ждём, пока всё уляжется.
            try { await Task.Delay(TimeSpan.FromSeconds(3), ct); } catch (OperationCanceledException) { return; }
            while (_signal.Reader.TryRead(out _)) { }

            try
            {
                var apps = InventoryScanner.ToInventory(InventoryScanner.ReadAll());
                var hash = Hash(apps);
                if (hash == _sentHash && !_forceSend) continue;
                await client.SendInventoryAsync(apps, ct);
                if (_sentHash != null && hash != _sentHash) log.LogInformation("Инвентарь изменился, отправлено {Count} записей", apps.Count);
                _sentHash = hash;
                _forceSend = false;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                log.LogDebug(ex, "Инвентарь не отправлен — повторю при следующем событии");
            }
        }
    }

    private static string Hash(List<InstalledApp> apps)
    {
        var sb = new StringBuilder();
        foreach (var a in apps) sb.Append(a.Key).Append('|').Append(a.Name).Append('|').Append(a.Version).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private async Task WatchAsync(RegistryHive hive, RegistryView view, string path, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                using var root = RegistryKey.OpenBaseKey(hive, view);
                using var key = root.OpenSubKey(path, false);
                if (key == null)
                {
                    await Task.Delay(TimeSpan.FromMinutes(5), ct);
                    continue;
                }
                using var evt = new AutoResetEvent(false);
                while (!ct.IsCancellationRequested)
                {
                    var rc = RegNotifyChangeKeyValue(key.Handle, true,
                        REG_NOTIFY_CHANGE_NAME | REG_NOTIFY_CHANGE_LAST_SET | REG_NOTIFY_THREAD_AGNOSTIC,
                        evt.SafeWaitHandle, true);
                    if (rc != 0) throw new Win32Exception(rc);
                    await WaitAsync(evt, ct);
                    RequestRescan();
                }
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Ошибка отслеживания реестра {View}, перезапуск через 30 с", view);
                try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { return; }
            }
        }
    }

    private static Task WaitAsync(WaitHandle handle, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reg = ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => tcs.TrySetResult(), null, Timeout.Infinite, true);
        var ctr = ct.Register(() => tcs.TrySetCanceled(ct));
        return tcs.Task.ContinueWith(t =>
        {
            reg.Unregister(null);
            ctr.Dispose();
            return t;
        }, TaskScheduler.Default).Unwrap();
    }

    private const uint REG_NOTIFY_CHANGE_NAME = 0x1;
    private const uint REG_NOTIFY_CHANGE_LAST_SET = 0x4;
    private const uint REG_NOTIFY_THREAD_AGNOSTIC = 0x10000000;

    [DllImport("advapi32.dll", SetLastError = false)]
    private static extern int RegNotifyChangeKeyValue(SafeRegistryHandle hKey, bool bWatchSubtree, uint dwNotifyFilter,
        SafeWaitHandle hEvent, bool fAsynchronous);
}

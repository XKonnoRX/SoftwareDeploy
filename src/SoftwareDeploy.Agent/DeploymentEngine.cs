using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.Options;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Agent;

/// <summary>
/// Приводит машину к желаемому состоянию: по одному пакету за раз (Windows Installer
/// не любит параллельных установок). Новое состояние с сервера прерывает очередь
/// после текущего пакета, и проход начинается заново.
/// </summary>
public sealed class DeploymentEngine(
    Detector detector,
    PackageCache cache,
    InstallerRunner installer,
    StatusReporter reporter,
    InventoryMonitor inventory,
    IOptions<AgentOptions> options,
    ILogger<DeploymentEngine> log)
{
    private sealed record Failure(int Attempts, DateTime NextRetryUtc);

    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly ConcurrentDictionary<string, Failure> _failures = new();
    private readonly ConcurrentDictionary<int, string> _lastReported = new();
    private volatile DesiredState? _state;
    private int _generation;
    private volatile bool _resetFailures;

    /// <summary>Занят, пока ставится пакет. Обновление агента берёт его, чтобы не прервать установку.</summary>
    public SemaphoreSlim Gate { get; } = new(1, 1);

    public void SetState(DesiredState state)
    {
        _state = state;
        Interlocked.Increment(ref _generation);
        log.LogInformation("Получено желаемое состояние: {Count} пакетов", state.Packages.Count);
        _signal.Writer.TryWrite(true);
    }

    public void Trigger(bool resetFailures = false)
    {
        if (resetFailures) _resetFailures = true;
        _signal.Writer.TryWrite(true);
    }

    /// <summary>После переподключения сервер должен заново получить все статусы.</summary>
    public void ResetReported() => _lastReported.Clear();

    public async Task RunAsync(CancellationToken ct)
    {
        while (await _signal.Reader.WaitToReadAsync(ct))
        {
            _signal.Reader.TryRead(out _);
            if (_resetFailures)
            {
                _resetFailures = false;
                _failures.Clear();
                _lastReported.Clear();
            }

            var state = _state;
            if (state == null) continue;
            var gen = Volatile.Read(ref _generation);
            var changedSomething = false;

            foreach (var p in state.Packages)
            {
                if (ct.IsCancellationRequested) return;
                if (gen != Volatile.Read(ref _generation)) break; // пришло новое состояние — начнём заново
                try
                {
                    await Gate.WaitAsync(ct);
                    try { changedSomething |= await ProcessAsync(p, ct); }
                    finally { Gate.Release(); }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
                catch (Exception ex)
                {
                    log.LogError(ex, "Ошибка обработки пакета {Name}", p.PackageName);
                    RegisterFailure(p);
                    Report(p, DeploymentState.Failed, null, ex.Message, false);
                }
            }

            if (changedSomething) inventory.RequestRescan();
            cache.Prune(state.Packages);
        }
    }

    /// <returns>true, если на машине что-то менялось.</returns>
    private async Task<bool> ProcessAsync(DesiredPackage p, CancellationToken ct)
    {
        var detected = await detector.DetectAsync(p, ct);

        if (p.Intent == AssignmentIntent.Install)
        {
            if (detected.Satisfies(p))
            {
                _failures.TryRemove(Key(p), out _);
                Report(p, DeploymentState.Installed, null,
                    detected.Version != null ? $"Обнаружена версия {detected.Version}" : "Обнаружено", false);
                return false;
            }
            if (IsBackedOff(p)) return false;

            var upgrade = detected.Installed;
            log.LogInformation("{Action} {Name} {Version}", upgrade ? "Обновление" : "Установка", p.PackageName, p.Version);
            Report(p, DeploymentState.Downloading, null, "Загрузка пакета", false);
            var file = await cache.EnsureAsync(p, ct);

            Report(p, DeploymentState.Installing, null,
                upgrade ? $"Обновление с версии {detected.Version}" : "Установка", false);
            var result = await installer.InstallAsync(p, file, ct);
            var after = await detector.DetectAsync(p, ct);

            if (result.Success && after.Satisfies(p))
            {
                _failures.TryRemove(Key(p), out _);
                Report(p, DeploymentState.Installed, result.ExitCode, result.Message, result.RebootRequired);
            }
            else if (result.Success && result.RebootRequired)
            {
                Report(p, DeploymentState.Installed, result.ExitCode,
                    "Установлено, обнаружение пройдёт после перезагрузки", true);
            }
            else if (result.Success)
            {
                RegisterFailure(p);
                Report(p, DeploymentState.Failed, result.ExitCode,
                    $"Установщик завершился с кодом {result.ExitCode}, но правило обнаружения не находит приложение" +
                    (after.Installed ? $" нужной версии (найдена {after.Version})" : ""), false);
            }
            else
            {
                RegisterFailure(p);
                Report(p, DeploymentState.Failed, result.ExitCode, result.Message, false);
            }
            return true;
        }

        // Удаление
        if (!detected.Installed)
        {
            _failures.TryRemove(Key(p), out _);
            Report(p, DeploymentState.Removed, null, "Не установлено", false);
            return false;
        }
        if (IsBackedOff(p)) return false;

        log.LogInformation("Удаление {Name}", p.PackageName);
        Report(p, DeploymentState.Uninstalling, null, $"Удаление версии {detected.Version}", false);
        var un = await installer.UninstallAsync(p, detected, ct);
        var left = await detector.DetectAsync(p, ct);
        // Некоторые деинсталляторы (NSIS, часть exe) копируют себя во временную папку и сразу
        // завершаются, а удаление идёт дальше. Ждём, пока запись исчезнет из реестра.
        for (var i = 0; i < 36 && un.Success && left.Installed && !un.RebootRequired; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
            left = await detector.DetectAsync(p, ct);
        }
        if (un.Success && (!left.Installed || un.RebootRequired))
        {
            _failures.TryRemove(Key(p), out _);
            Report(p, DeploymentState.Removed, un.ExitCode, un.Message, un.RebootRequired);
        }
        else
        {
            RegisterFailure(p);
            Report(p, DeploymentState.Failed, un.ExitCode,
                un.Success ? "Команда удаления выполнена, но приложение всё ещё обнаруживается" : un.Message, false);
        }
        return true;
    }

    private static string Key(DesiredPackage p) => $"{p.VersionId}:{p.Intent}";

    private bool IsBackedOff(DesiredPackage p)
    {
        if (!_failures.TryGetValue(Key(p), out var f)) return false;
        if (f.Attempts >= options.Value.MaxRetries) return true;
        return DateTime.UtcNow < f.NextRetryUtc;
    }

    private void RegisterFailure(DesiredPackage p)
    {
        _failures.AddOrUpdate(Key(p),
            _ => new Failure(1, DateTime.UtcNow.AddMinutes(15)),
            (_, f) => new Failure(f.Attempts + 1,
                DateTime.UtcNow.AddMinutes(Math.Min(15 * Math.Pow(2, f.Attempts), 360))));
    }

    private void Report(DesiredPackage p, DeploymentState state, int? exitCode, string? message, bool reboot)
    {
        var sig = $"{p.VersionId}|{state}|{exitCode}|{message}|{reboot}";
        if (_lastReported.TryGetValue(p.PackageId, out var last) && last == sig) return;
        _lastReported[p.PackageId] = sig;
        reporter.Report(new StatusReport(p.PackageId, p.VersionId, state, exitCode, message, reboot, DateTime.UtcNow));
    }
}

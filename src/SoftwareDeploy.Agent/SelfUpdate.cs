using System.Diagnostics;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Options;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Agent;

public sealed record UpdatePlan(string ServiceName, string TargetExe, string NewExe, string Sha256, string Version,
    string UpdateDirectory, string LogFile, int HealthTimeoutSeconds);

public sealed record UpdateResult(string Version, bool Success, string Message);

/// <summary>Попытки перейти на конкретный файл (по хэшу), чтобы не обновляться по кругу.</summary>
public sealed record UpdateAttempts(string Version, string Sha256, int Attempts, DateTime LastAttemptUtc);

/// <summary>Файлы, через которые общаются служба и процесс-установщик обновления.</summary>
public static class UpdateFiles
{
    public static string Plan(string dir) => Path.Combine(dir, "plan.json");
    public static string Result(string dir) => Path.Combine(dir, "result.json");
    public static string Attempts(string dir) => Path.Combine(dir, "attempts.json");

    /// <summary>Сюда агент пишет свою версию, когда успешно связался с сервером.</summary>
    public static string Healthy(string dir) => Path.Combine(dir, "healthy.txt");

    public static T? Read<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), JsonDefaults.Options) : null; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public static void Write<T>(string path, T value)
    {
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value, JsonDefaults.Options));
        File.Move(path + ".tmp", path, true);
    }

    public static string Hash(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }
}

/// <summary>
/// Обновление самого агента. Скачивает предложенную сервером версию, дожидается паузы между
/// установками и запускает отдельный процесс (копию текущего exe), который заменит файл службы.
/// </summary>
public sealed class AgentUpdater(ServerClient client, DeploymentEngine engine, IOptions<AgentOptions> options, ILogger<AgentUpdater> log)
{
    public const string ServiceName = "SoftwareDeployAgent";
    private const int MaxAttempts = 3;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromHours(1);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(10);

    private readonly string _dir = options.Value.UpdateDirectory;
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private readonly object _lock = new();
    private AgentUpdateOffer? _offer;
    private DateTime _notBeforeUtc;

    public void SetOffer(AgentUpdateOffer? offer)
    {
        lock (_lock)
        {
            if (offer?.ReleaseId != _offer?.ReleaseId && offer != null)
                _notBeforeUtc = DateTime.UtcNow.AddSeconds(Random.Shared.Next(0, Math.Max(0, offer.JitterSeconds) + 1));
            _offer = offer;
        }
        _signal.Writer.TryWrite(true);
    }

    /// <summary>Команда администратора «Повторить ошибки»: забыть неудачные попытки и не ждать.</summary>
    public void RetryNow()
    {
        try { File.Delete(UpdateFiles.Attempts(_dir)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogWarning(ex, "Счётчик попыток не сброшен"); }
        lock (_lock) _notBeforeUtc = DateTime.UtcNow;
        _signal.Writer.TryWrite(true);
    }

    /// <summary>Вызывается после успешной связи с сервером: подтверждает работоспособность и сообщает итог.</summary>
    public async Task OnConnectedAsync(CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            await File.WriteAllTextAsync(UpdateFiles.Healthy(_dir), ServerClient.AgentVersion, ct);

            var attempts = UpdateFiles.Read<UpdateAttempts>(UpdateFiles.Attempts(_dir));
            var result = UpdateFiles.Read<UpdateResult>(UpdateFiles.Result(_dir));
            if (attempts != null && attempts.Version == ServerClient.AgentVersion)
            {
                await client.SendUpdateStatusAsync(new AgentUpdateReport(attempts.Version, AgentUpdateState.Updated, "Агент обновлён"), ct);
                File.Delete(UpdateFiles.Attempts(_dir));
                File.Delete(UpdateFiles.Result(_dir));
                log.LogInformation("Агент обновлён до {Version}", attempts.Version);
            }
            else if (result is { Success: false })
            {
                await client.SendUpdateStatusAsync(new AgentUpdateReport(result.Version, AgentUpdateState.RolledBack, result.Message), ct);
                File.Delete(UpdateFiles.Result(_dir));
                log.LogWarning("Обновление до {Version} отменено: {Message}", result.Version, result.Message);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Не удалось сообщить итог обновления агента");
        }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            AgentUpdateOffer? offer;
            TimeSpan wait;
            lock (_lock)
            {
                offer = _offer;
                wait = _notBeforeUtc - DateTime.UtcNow;
            }

            var due = offer != null && offer.Version != ServerClient.AgentVersion;
            if (due && wait <= TimeSpan.Zero && MayTry(offer!))
            {
                try { await UpdateAsync(offer!, ct); }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log.LogError(ex, "Не удалось обновить агент до {Version}", offer!.Version);
                    await ReportAsync(offer.Version, AgentUpdateState.Failed, ex.Message, ct);
                }
            }

            var sleep = due && wait > TimeSpan.Zero && wait < CheckInterval ? wait : CheckInterval;
            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(sleep);
            try { await _signal.Reader.ReadAsync(timer.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }

    private bool MayTry(AgentUpdateOffer offer)
    {
        var a = UpdateFiles.Read<UpdateAttempts>(UpdateFiles.Attempts(_dir));
        if (a == null || a.Sha256 != offer.Sha256) return true;
        return a.Attempts < MaxAttempts && DateTime.UtcNow - a.LastAttemptUtc >= RetryDelay;
    }

    private async Task UpdateAsync(AgentUpdateOffer offer, CancellationToken ct)
    {
        var currentExe = Environment.ProcessPath ?? throw new InvalidOperationException("Не определён путь к exe агента");
        if (!WindowsServiceHelpers.IsWindowsService())
        {
            log.LogInformation("Доступна версия агента {Version}, но агент запущен не как служба — пропускаю", offer.Version);
            return;
        }
        if (File.Exists(Path.Combine(AppContext.BaseDirectory, "SoftwareDeploy.Agent.dll")))
            throw new InvalidOperationException("Агент установлен не из однофайловой сборки, обновить его автоматически нельзя");

        // Попытку считаем сразу: сбой на любом шаге не должен приводить к бесконечным скачиваниям.
        Directory.CreateDirectory(_dir);
        var previous = UpdateFiles.Read<UpdateAttempts>(UpdateFiles.Attempts(_dir));
        var count = previous?.Sha256 == offer.Sha256 ? previous.Attempts + 1 : 1;
        UpdateFiles.Write(UpdateFiles.Attempts(_dir), new UpdateAttempts(offer.Version, offer.Sha256, count, DateTime.UtcNow));

        var newExe = Path.Combine(_dir, $"agent-{offer.Sha256}.exe");
        CleanUp(newExe);
        if (!File.Exists(newExe) || UpdateFiles.Hash(newExe) != offer.Sha256)
        {
            log.LogInformation("Загрузка агента {Version}", offer.Version);
            await ReportAsync(offer.Version, AgentUpdateState.Downloading, null, ct);
            var part = newExe + ".part";
            await client.DownloadAgentAsync(offer.ReleaseId, part, ct);
            var hash = UpdateFiles.Hash(part);
            if (hash != offer.Sha256)
            {
                File.Delete(part);
                throw new InvalidDataException("Хэш загруженного агента не совпал");
            }
            File.Move(part, newExe, true);
        }

        // Ждём, пока закончится текущая установка пакета, и не даём начаться следующей.
        await engine.Gate.WaitAsync(ct);
        try
        {
            lock (_lock)
            {
                if (_offer?.ReleaseId != offer.ReleaseId) return; // пока качали, версию отозвали
            }

            var helper = Path.Combine(_dir, $"updater-{Guid.NewGuid():N}.exe");
            File.Copy(currentExe, helper);
            var plan = UpdateFiles.Plan(_dir);
            UpdateFiles.Write(plan, new UpdatePlan(ServiceName, currentExe, newExe, offer.Sha256, offer.Version, _dir,
                Path.Combine(options.Value.LogDirectory, "update.log"), 180));

            await ReportAsync(offer.Version, AgentUpdateState.Applying, null, ct);
            log.LogInformation("Перехожу на версию {Version}, служба будет перезапущена", offer.Version);
            using var proc = Process.Start(new ProcessStartInfo(helper)
            {
                ArgumentList = { UpdateApplier.Argument, plan },
                UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = _dir,
            }) ?? throw new InvalidOperationException("Не удалось запустить процесс обновления");

            // Обычно служба останавливается здесь и ожидание отменяется.
            await proc.WaitForExitAsync(ct);
            var result = UpdateFiles.Read<UpdateResult>(UpdateFiles.Result(_dir));
            File.Delete(UpdateFiles.Result(_dir));
            throw new InvalidOperationException(result?.Message
                ?? $"Процесс обновления завершился с кодом {proc.ExitCode}, не перезапустив службу (см. update.log)");
        }
        finally { engine.Gate.Release(); }
    }

    private async Task ReportAsync(string version, AgentUpdateState state, string? message, CancellationToken ct)
    {
        try { await client.SendUpdateStatusAsync(new AgentUpdateReport(version, state, message), ct); }
        catch (Exception ex) when (!ct.IsCancellationRequested) { log.LogDebug(ex, "Статус обновления не отправлен"); }
    }

    private void CleanUp(string keep)
    {
        foreach (var f in Directory.GetFiles(_dir, "updater-*.exe").Concat(Directory.GetFiles(_dir, "agent-*")))
        {
            if (f.StartsWith(keep, StringComparison.OrdinalIgnoreCase)) continue;
            try { File.Delete(f); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogDebug(ex, "{File} занят", f); }
        }
    }
}

public interface IServiceControl
{
    /// <summary>Останавливает службу; если уже остановлена — ничего не делает.</summary>
    void Stop();
    void Start();
}

public sealed class WindowsServiceControl(string name) : IServiceControl
{
    public void Stop()
    {
        using var sc = new ServiceController(name);
        if (sc.Status == ServiceControllerStatus.Stopped) return;
        if (sc.Status == ServiceControllerStatus.StartPending)
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
        if (sc.Status != ServiceControllerStatus.StopPending) sc.Stop();
        sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(90));
    }

    public void Start()
    {
        using var sc = new ServiceController(name);
        if (sc.Status == ServiceControllerStatus.Running) return;
        if (sc.Status != ServiceControllerStatus.StartPending) sc.Start();
        sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
    }
}

/// <summary>
/// Отдельный процесс: останавливает службу, меняет exe, запускает и ждёт, что новый агент
/// свяжется с сервером. Не дождался — возвращает прежний exe.
/// </summary>
public static class UpdateApplier
{
    public const string Argument = "--apply-update";

    public static int Run(string planPath)
    {
        var plan = UpdateFiles.Read<UpdatePlan>(planPath);
        if (plan == null) return 2;
        return Apply(plan, new WindowsServiceControl(plan.ServiceName)) ? 0 : 1;
    }

    public static bool Apply(UpdatePlan plan, IServiceControl service)
    {
        void Log(string text)
        {
            try { File.AppendAllText(plan.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}{Environment.NewLine}", Encoding.UTF8); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        var backup = plan.TargetExe + ".bak";
        var healthy = UpdateFiles.Healthy(plan.UpdateDirectory);
        var swapped = false;
        string error;
        try
        {
            Log($"Обновление до {plan.Version}");
            if (UpdateFiles.Hash(plan.NewExe) != plan.Sha256) throw new InvalidDataException("Файл новой версии повреждён");
            File.Delete(UpdateFiles.Result(plan.UpdateDirectory));
            File.Copy(plan.TargetExe, backup, true);

            service.Stop();
            File.Delete(healthy);
            Replace(plan.NewExe, plan.TargetExe, service);
            swapped = true;
            service.Start();

            if (WaitHealthy(healthy, plan))
            {
                UpdateFiles.Write(UpdateFiles.Result(plan.UpdateDirectory), new UpdateResult(plan.Version, true, "OK"));
                Log("Новая версия работает");
                return true;
            }
            error = $"Новая версия за {plan.HealthTimeoutSeconds} с не связалась с сервером";
        }
        catch (Exception ex)
        {
            error = ex.Message;
            Log(ex.ToString());
        }

        // Итог пишем до запуска: прежний агент прочитает его при первом же подключении.
        try
        {
            Log($"Откат: {error}");
            if (swapped) Replace(backup, plan.TargetExe, service);
            UpdateFiles.Write(UpdateFiles.Result(plan.UpdateDirectory),
                new UpdateResult(plan.Version, false, error + (swapped ? ". Возвращена прежняя версия" : ". Файл агента не менялся")));
        }
        catch (Exception ex) { Log("Ошибка отката: " + ex); }

        for (var i = 0; i < 5; i++)
        {
            try
            {
                service.Start();
                Log("Прежняя служба запущена");
                break;
            }
            catch (Exception ex)
            {
                Log("Служба не запустилась: " + ex.Message);
                Thread.Sleep(5000);
            }
        }
        return false;
    }

    /// <summary>Копия рядом + атомарная замена: exe службы никогда не остаётся записанным наполовину.</summary>
    private static void Replace(string source, string target, IServiceControl service)
    {
        var staged = target + ".new";
        File.Copy(source, staged, true);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                service.Stop(); // SCM мог перезапустить упавшую службу
                File.Move(staged, target, true);
                return;
            }
            catch (Exception ex) when (attempt < 30 && (ex is IOException or UnauthorizedAccessException))
            {
                Thread.Sleep(1000); // процесс ещё завершается и держит файл
            }
        }
    }

    private static bool WaitHealthy(string file, UpdatePlan plan)
    {
        var until = DateTime.UtcNow.AddSeconds(plan.HealthTimeoutSeconds);
        while (DateTime.UtcNow < until)
        {
            try
            {
                if (File.Exists(file) && File.ReadAllText(file).Trim() == plan.Version) return true;
            }
            catch (IOException) { }
            Thread.Sleep(500);
        }
        return false;
    }
}

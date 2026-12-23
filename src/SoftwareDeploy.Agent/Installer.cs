using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Agent;

public sealed record InstallResult(bool Success, int ExitCode, bool RebootRequired, string Message);

/// <summary>Кэш пакетов: %ProgramData%\SoftwareDeploy\Cache\{sha256}.ext, с проверкой хэша.</summary>
public sealed class PackageCache(ServerClient client, IOptions<AgentOptions> options, ILogger<PackageCache> log)
{
    private readonly string _dir = options.Value.CacheDirectory;

    public string PathFor(DesiredPackage p) =>
        Path.Combine(_dir, p.Sha256.ToLowerInvariant() + Path.GetExtension(p.FileName).ToLowerInvariant());

    public async Task<string> EnsureAsync(DesiredPackage p, CancellationToken ct)
    {
        Directory.CreateDirectory(_dir);
        var path = PathFor(p);
        if (File.Exists(path) && await HashAsync(path, ct) == p.Sha256.ToLowerInvariant())
        {
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            return path;
        }

        var part = path + ".part";
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await client.DownloadAsync(p.VersionId, part, ct);
                break;
            }
            catch (Exception ex) when (attempt < 3 && !ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "Ошибка загрузки {Name} (попытка {N}), докачаю", p.PackageName, attempt);
                await Task.Delay(TimeSpan.FromSeconds(10 * attempt), ct);
            }
        }

        var hash = await HashAsync(part, ct);
        if (hash != p.Sha256.ToLowerInvariant())
        {
            File.Delete(part);
            throw new InvalidDataException($"Хэш загруженного файла не совпал (ожидался {p.Sha256}, получен {hash})");
        }
        File.Move(part, path, true);
        log.LogInformation("Загружен {Name} {Version} ({Size:N0} байт)", p.PackageName, p.Version, p.Size);
        return path;
    }

    /// <summary>Удаляет файлы кэша, которые не нужны текущему состоянию и не использовались 7 дней.</summary>
    public void Prune(IEnumerable<DesiredPackage> keep)
    {
        try
        {
            if (!Directory.Exists(_dir)) return;
            var needed = keep.Select(PathFor).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var f in Directory.GetFiles(_dir))
            {
                if (needed.Contains(f)) continue;
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-7)) File.Delete(f);
            }
        }
        catch (Exception ex) { log.LogDebug(ex, "Очистка кэша"); }
    }

    private static async Task<string> HashAsync(string path, CancellationToken ct)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, true);
        return Convert.ToHexString(await SHA256.HashDataAsync(fs, ct)).ToLowerInvariant();
    }
}

public sealed partial class InstallerRunner(IOptions<AgentOptions> options, ILogger<InstallerRunner> log)
{
    private const int ErrorInstallAlreadyRunning = 1618;
    private readonly AgentOptions _opt = options.Value;

    [GeneratedRegex(@"^\{[0-9A-Fa-f\-]{36}\}$")]
    private static partial Regex ProductCodeRegex();

    public async Task<InstallResult> InstallAsync(DesiredPackage p, string file, CancellationToken ct)
    {
        Directory.CreateDirectory(_opt.LogDirectory);
        switch (p.InstallerType)
        {
            case InstallerType.Msi:
            {
                var msiLog = MsiLogPath(p, "install");
                return await RunWithMsiRetryAsync(p, "msiexec.exe",
                    $"/i \"{file}\" /qn /norestart /l*v \"{msiLog}\" {p.InstallArgs}".Trim(), null, ct, msiLog);
            }
            case InstallerType.Exe:
                return await RunWithMsiRetryAsync(p, file, p.InstallArgs ?? "", Path.GetDirectoryName(file), ct, null);
            case InstallerType.Zip:
            {
                var dir = ExtractDir(p);
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                ZipFile.ExtractToDirectory(file, dir);
                return await RunWithMsiRetryAsync(p, "cmd.exe", $"/s /c \"{ResolveInDir(p.InstallArgs ?? "", dir)}\"", dir, ct, null);
            }
            default:
                return new InstallResult(false, -1, false, "Неизвестный тип установщика");
        }
    }

    public async Task<InstallResult> UninstallAsync(DesiredPackage p, DetectionResult detected, CancellationToken ct)
    {
        Directory.CreateDirectory(_opt.LogDirectory);
        if (!string.IsNullOrWhiteSpace(p.UninstallCommand))
        {
            var dir = Directory.Exists(ExtractDir(p)) ? ExtractDir(p) : _opt.WorkDirectory;
            Directory.CreateDirectory(dir);
            return await RunWithMsiRetryAsync(p, "cmd.exe", $"/s /c \"{ResolveInDir(p.UninstallCommand, dir)}\"", dir, ct, null);
        }

        if (p.Detection.Type == DetectionType.MsiProductCode && p.Detection.ProductCode is { } code && ProductCodeRegex().IsMatch(code))
        {
            var msiLog = MsiLogPath(p, "uninstall");
            return await RunWithMsiRetryAsync(p, "msiexec.exe", $"/x {code} /qn /norestart /l*v \"{msiLog}\"", null, ct, msiLog);
        }

        // Удаляем все подходящие записи: под маску «Foo*» может попасть несколько программ.
        var entries = p.Detection.Type == DetectionType.Registry ? Detector.FindAll(p)
            : detected.Entry != null ? [detected.Entry] : [];
        if (entries.Count == 0)
            return new InstallResult(false, -1, false,
                "Приложение найдено не через реестр, поэтому команду удаления не подобрать. Укажите команду удаления в версии пакета.");

        var results = new List<(UninstallEntry Entry, InstallResult Result)>();
        foreach (var entry in entries)
        {
            var (plan, error) = UninstallCommands.For(entry);
            if (plan == null)
            {
                results.Add((entry, new InstallResult(false, -1, false, error!)));
                continue;
            }
            log.LogInformation("Удаление «{Name}» ({Kind})", entry.DisplayName, plan.Kind);
            var msiLog = plan.IsMsi ? MsiLogPath(p, "uninstall") : null;
            var args = plan.IsMsi ? $"{plan.Args} /l*v \"{msiLog}\"" : plan.Args;
            var dir = plan.IsMsi ? null : Path.GetDirectoryName(plan.Exe) is { Length: > 0 } d && Directory.Exists(d) ? d : _opt.WorkDirectory;
            var r = await RunWithMsiRetryAsync(p, plan.Exe, args, dir, ct, msiLog);
            results.Add((entry, r with { Message = $"{r.Message} ({plan.Kind})" }));
        }

        if (results.Count == 1) return results[0].Result;
        var failed = results.Where(x => !x.Result.Success).ToList();
        return new InstallResult(failed.Count == 0, failed.FirstOrDefault().Result?.ExitCode ?? 0,
            results.Any(x => x.Result.RebootRequired),
            string.Join("; ", results.Select(x => $"{x.Entry.DisplayName}: {x.Result.Message}")));
    }

    /// <summary>
    /// "setup.exe /S" → "\"C:\...\Work\v5\setup.exe\" /S", если файл лежит в папке пакета.
    /// Не зависим от того, ищет ли cmd исполняемые файлы в текущей папке.
    /// </summary>
    private static string ResolveInDir(string command, string dir)
    {
        command = command.Trim();
        string first, rest;
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            if (end < 0) return command;
            first = command[1..end];
            rest = command[(end + 1)..];
        }
        else
        {
            var sp = command.IndexOf(' ');
            first = sp < 0 ? command : command[..sp];
            rest = sp < 0 ? "" : command[sp..];
        }
        if (Path.IsPathRooted(first) || first.Length == 0) return command;
        var full = Path.GetFullPath(Path.Combine(dir, first));
        return File.Exists(full) && full.StartsWith(Path.GetFullPath(dir), StringComparison.OrdinalIgnoreCase)
            ? $"\"{full}\"{rest}"
            : command;
    }

    private string ExtractDir(DesiredPackage p) => Path.Combine(_opt.WorkDirectory, $"v{p.VersionId}");

    private string MsiLogPath(DesiredPackage p, string op) =>
        Path.Combine(_opt.LogDirectory, $"{Sanitize(p.PackageName)}_{Sanitize(p.Version)}_{op}_{DateTime.Now:yyyyMMdd-HHmmss}.log");

    private static string Sanitize(string s) => string.Concat(s.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ' ' ? '_' : c));

    /// <summary>Запуск с повтором, если занят Windows Installer (код 1618).</summary>
    private async Task<InstallResult> RunWithMsiRetryAsync(DesiredPackage p, string exe, string args, string? workDir,
        CancellationToken ct, string? msiLog)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = await RunAsync(p, exe, args, workDir, ct, msiLog);
            if (result.ExitCode != ErrorInstallAlreadyRunning || attempt >= 10) return result;
            log.LogInformation("Windows Installer занят другой установкой, жду минуту ({N}/10)", attempt);
            await Task.Delay(TimeSpan.FromMinutes(1), ct);
        }
    }

    private async Task<InstallResult> RunAsync(DesiredPackage p, string exe, string args, string? workDir,
        CancellationToken ct, string? msiLog)
    {
        log.LogInformation("Запуск: {Exe} {Args}", exe, args);
        var psi = new ProcessStartInfo(exe, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workDir ?? Environment.SystemDirectory,
        };
        psi.Environment.Remove("NoDefaultCurrentDirectoryInExePath");
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Не удалось запустить процесс");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, p.TimeoutMinutes)));
        try
        {
            await proc.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            if (ct.IsCancellationRequested) throw;
            return new InstallResult(false, -1, false, $"Превышен таймаут {p.TimeoutMinutes} мин, процесс остановлен");
        }

        var code = proc.ExitCode;
        var successCodes = p.SuccessExitCodes.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(s => int.TryParse(s.Trim(), out var c) ? c : int.MinValue).ToHashSet();
        var success = successCodes.Contains(code);
        var reboot = code is 3010 or 1641;
        var message = success
            ? (reboot ? "Успешно, требуется перезагрузка" : "Успешно")
            : $"Код возврата {code}: {Describe(code)}" + (msiLog != null ? $". Журнал MSI: {msiLog}" : "");
        log.LogInformation("Завершено с кодом {Code} ({Message})", code, message);
        return new InstallResult(success, code, reboot, message);
    }

    private static string Describe(int code) => code switch
    {
        1602 => "отменено пользователем",
        1603 => "критическая ошибка установки (см. журнал MSI)",
        1605 => "продукт не установлен",
        1618 => "выполняется другая установка",
        1619 => "не удалось открыть пакет",
        1620 => "пакет повреждён",
        1625 => "установка запрещена политикой",
        1633 => "платформа не поддерживается",
        1638 => "установлена другая версия продукта",
        1639 => "неверные параметры командной строки",
        -1 => "процесс не завершился",
        _ => "ошибка установщика",
    };
}

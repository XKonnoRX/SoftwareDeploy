using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using SoftwareDeploy.Shared;

namespace SoftwareDeploy.Agent;

public sealed record DetectionResult(bool Installed, string? Version, UninstallEntry? Entry)
{
    public static readonly DetectionResult NotInstalled = new(false, null, null);

    /// <summary>Установлено и версия не ниже требуемой (если проверка версии включена).</summary>
    public bool Satisfies(DesiredPackage p)
    {
        if (!Installed) return false;
        if (!p.Detection.CheckVersion || !VersionUtil.IsKnown(Version) || !VersionUtil.IsKnown(p.Version)) return true;
        return VersionUtil.Compare(Version, p.Version) >= 0;
    }
}

public static class DesiredPackageExtensions
{
    /// <summary>Правило удаления: у пакета нет файла, программа только удаляется.</summary>
    public static bool IsRemovalRule(this DesiredPackage p) => string.IsNullOrEmpty(p.Sha256);
}

public sealed class Detector(ILogger<Detector> log)
{
    public async Task<DetectionResult> DetectAsync(DesiredPackage p, CancellationToken ct)
    {
        var d = p.Detection;
        switch (d.Type)
        {
            case DetectionType.MsiProductCode:
            {
                var code = d.ProductCode?.Trim();
                if (string.IsNullOrEmpty(code)) return DetectionResult.NotInstalled;
                var entry = InventoryScanner.ReadAll()
                    .Where(e => !e.Scope.StartsWith("user:") && string.Equals(e.KeyName, code, StringComparison.OrdinalIgnoreCase))
                    .FirstOrDefault();
                return entry == null ? DetectionResult.NotInstalled : new DetectionResult(true, entry.DisplayVersion, entry);
            }

            case DetectionType.Registry:
            {
                var best = FindAll(p)
                    .OrderByDescending(e => e.DisplayVersion, Comparer<string?>.Create(VersionUtil.Compare))
                    .FirstOrDefault();
                return best == null ? DetectionResult.NotInstalled : new DetectionResult(true, best.DisplayVersion, best);
            }

            case DetectionType.File:
            {
                if (string.IsNullOrWhiteSpace(d.FilePath)) return DetectionResult.NotInstalled;
                var path = Environment.ExpandEnvironmentVariables(d.FilePath.Trim().Trim('"'));
                if (!File.Exists(path)) return DetectionResult.NotInstalled;
                string? ver = null;
                try
                {
                    var fvi = FileVersionInfo.GetVersionInfo(path);
                    if (fvi.FileMajorPart + fvi.FileMinorPart + fvi.FileBuildPart + fvi.FilePrivatePart > 0)
                        ver = $"{fvi.FileMajorPart}.{fvi.FileMinorPart}.{fvi.FileBuildPart}.{fvi.FilePrivatePart}";
                    else ver = fvi.ProductVersion;
                }
                catch { }
                return new DetectionResult(true, ver, null);
            }

            case DetectionType.Script:
                return await RunScriptAsync(d.Script ?? "", ct);

            default:
                return DetectionResult.NotInstalled;
        }
    }

    private async Task<DetectionResult> RunScriptAsync(string script, CancellationToken ct)
    {
        var file = Path.Combine(Path.GetTempPath(), $"sd-detect-{Guid.NewGuid():N}.ps1");
        await File.WriteAllTextAsync(file, script, new UTF8Encoding(true), ct);
        try
        {
            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -File \"{file}\"")
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardOutput = true, RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEndAsync(ct);
            var stderr = proc.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(5));
            try { await proc.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(true); } catch { }
                throw;
            }
            var output = (await stdout).Trim();
            if (proc.ExitCode != 0) return DetectionResult.NotInstalled;
            var first = output.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            return new DetectionResult(true, VersionUtil.IsKnown(first) ? first : null, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning(ex, "Ошибка скрипта обнаружения");
            return DetectionResult.NotInstalled;
        }
        finally
        {
            try { File.Delete(file); } catch { }
        }
    }

    /// <summary>
    /// Все записи Uninstall, подходящие под DisplayName пакета. Для правил удаления — только
    /// видимые в «Программы и компоненты»: скрытые компоненты и обновления маска не задевает.
    /// </summary>
    public static List<UninstallEntry> FindAll(DesiredPackage p)
    {
        if (p.Detection.Type != DetectionType.Registry || string.IsNullOrWhiteSpace(p.Detection.DisplayNamePattern)) return [];
        var rx = WildcardToRegex(p.Detection.DisplayNamePattern);
        return InventoryScanner.ReadAll()
            .Where(e => e.DisplayName != null && rx.IsMatch(e.DisplayName.Trim()))
            .Where(e => !p.IsRemovalRule() || (!e.SystemComponent && !e.IsUpdate))
            .ToList();
    }

    public static Regex WildcardToRegex(string pattern) =>
        new("^" + Regex.Escape(pattern.Trim()).Replace(@"\*", ".*").Replace(@"\?", ".") + "$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
}

using System.Text;
using System.Text.RegularExpressions;

namespace SoftwareDeploy.Agent;

/// <summary>Как тихо удалить программу, о которой известна только её запись в Uninstall.</summary>
public sealed record UninstallPlan(string Exe, string Args, string Kind, bool IsMsi);

/// <summary>
/// Подбирает команду тихого удаления по записи реестра: MSI → msiexec /x, QuietUninstallString,
/// Inno Setup → /VERYSILENT, NSIS → /S. Для неизвестных установщиков команду не угадываем:
/// запуск без тихих ключей от имени SYSTEM повис бы на невидимом окне до таймаута.
/// </summary>
public static partial class UninstallCommands
{
    [GeneratedRegex(@"\{[0-9A-Fa-f]{8}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}-[0-9A-Fa-f]{12}\}")]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"^\s*""?(?:[a-z]:\\windows\\(?:system32|syswow64)\\)?msiexec(?:\.exe)?""?\s", RegexOptions.IgnoreCase)]
    private static partial Regex MsiExecRegex();

    [GeneratedRegex(@"(^|\s)(/S|/silent|/verysilent|/quiet|/qn|-silent|--silent|-q|--uninstall-silent)(\s|$)", RegexOptions.IgnoreCase)]
    private static partial Regex SilentSwitchRegex();

    public static (UninstallPlan? Plan, string? Error) For(UninstallEntry e)
    {
        // 1. Windows Installer: ProductCode — имя ключа или GUID в UninstallString ("MsiExec.exe /I{...}").
        var code = GuidRegex().IsMatch(e.KeyName) && e.KeyName.Length == 38 && e.WindowsInstaller ? e.KeyName : null;
        if (code == null && e.UninstallString != null && MsiExecRegex().IsMatch(e.UninstallString + " "))
            code = GuidRegex().Match(e.UninstallString).Value is { Length: 38 } g ? g : null;
        if (code != null)
            return (new UninstallPlan("msiexec.exe", $"/x {code.ToUpperInvariant()} /qn /norestart", "MSI", true), null);

        // 2. Тихая команда, которую оставил сам установщик.
        if (!string.IsNullOrWhiteSpace(e.QuietUninstallString))
            return (Split(e.QuietUninstallString) is { } q ? q with { Kind = "QuietUninstallString" } : Shell(e.QuietUninstallString, "QuietUninstallString"), null);

        if (string.IsNullOrWhiteSpace(e.UninstallString))
            return (null, "У программы нет команды удаления в реестре. Укажите команду удаления в правиле.");

        var plan = Split(e.UninstallString);
        if (plan == null)
            return (null, $"Не найден файл удаления из реестра: {e.UninstallString}");

        // 3. Ключи уже тихие — запускаем как есть.
        if (SilentSwitchRegex().IsMatch(plan.Args))
            return (plan with { Kind = "UninstallString" }, null);

        // 4. Inno Setup: ключ "<AppId>_is1", файл unins000.exe.
        var file = Path.GetFileName(plan.Exe);
        if (e.KeyName.EndsWith("_is1", StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(file, @"^unins\d{3}\.exe$", RegexOptions.IgnoreCase))
            return (plan with { Args = Join(plan.Args, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART"), Kind = "Inno Setup" }, null);

        // 5. NSIS: в файле удаления есть сигнатура Nullsoft.
        if (IsNsis(plan.Exe))
            return (plan with { Args = Join(plan.Args, "/S"), Kind = "NSIS" }, null);

        return (null, $"Не удалось определить ключи тихого удаления (установщик неизвестного типа). " +
                      $"Команда из реестра: {e.UninstallString}. Укажите в правиле команду удаления с тихими ключами.");
    }

    /// <summary>"C:\Program Files\X\uninst.exe" /a  или  C:\Program Files\X\uninst.exe /a (без кавычек) → exe + аргументы.</summary>
    public static UninstallPlan? Split(string command)
    {
        command = Environment.ExpandEnvironmentVariables(command.Trim());
        if (command.StartsWith('"'))
        {
            var end = command.IndexOf('"', 1);
            if (end < 0) return null;
            var exe = command[1..end];
            return File.Exists(exe) ? new UninstallPlan(exe, command[(end + 1)..].Trim(), "", false) : null;
        }

        // Без кавычек путь может содержать пробелы: ищем самый длинный существующий префикс.
        var parts = command.Split(' ');
        for (var i = parts.Length; i >= 1; i--)
        {
            var exe = string.Join(' ', parts[..i]);
            if (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(exe))
                return new UninstallPlan(exe, string.Join(' ', parts[i..]).Trim(), "", false);
        }
        return null;
    }

    private static UninstallPlan Shell(string command, string kind) =>
        new("cmd.exe", $"/s /c \"{command}\"", kind, false);

    private static string Join(string a, string b) => string.IsNullOrWhiteSpace(a) ? b : a + " " + b;

    private static bool IsNsis(string exe)
    {
        try
        {
            using var fs = File.OpenRead(exe);
            var buf = new byte[(int)Math.Min(fs.Length, 4 * 1024 * 1024)];
            var read = fs.ReadAtLeast(buf, buf.Length, false);
            return Encoding.ASCII.GetString(buf, 0, read).Contains("Nullsoft", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }
}

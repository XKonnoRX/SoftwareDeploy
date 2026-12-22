using System.Text.Json;
using System.Text.Json.Serialization;

namespace SoftwareDeploy.Shared;

/// <summary>Тип установщика пакета.</summary>
public enum InstallerType
{
    /// <summary>Windows Installer (.msi). Ставится через msiexec /i … /qn.</summary>
    Msi,
    /// <summary>Исполняемый файл (.exe) с параметрами тихой установки.</summary>
    Exe,
    /// <summary>ZIP-архив: распаковывается, затем выполняется командная строка внутри папки.</summary>
    Zip,
}

/// <summary>Способ проверки, установлено ли приложение.</summary>
public enum DetectionType
{
    /// <summary>Наличие ключа {ProductCode} в Uninstall (HKLM, 64 и 32 бит).</summary>
    MsiProductCode,
    /// <summary>Поиск по DisplayName (маска с *) в ветках Uninstall.</summary>
    Registry,
    /// <summary>Наличие файла (и его версия).</summary>
    File,
    /// <summary>PowerShell-скрипт: код возврата 0 = установлено, первая строка вывода = версия.</summary>
    Script,
}

public enum AssignmentIntent
{
    Install,
    Uninstall,
}

public enum TargetType
{
    All,
    Device,
    AdGroup,
    OrganizationalUnit,
    Collection,
}

public enum DeploymentState
{
    Pending,
    Downloading,
    Installing,
    Installed,
    Uninstalling,
    Removed,
    Failed,
}

public sealed record DetectionRule(
    DetectionType Type,
    string? ProductCode,
    string? DisplayNamePattern,
    string? FilePath,
    string? Script,
    bool CheckVersion);

/// <summary>Один элемент желаемого состояния устройства.</summary>
public sealed record DesiredPackage(
    int PackageId,
    string PackageName,
    int VersionId,
    string Version,
    AssignmentIntent Intent,
    InstallerType InstallerType,
    string FileName,
    string Sha256,
    long Size,
    string? InstallArgs,
    string? UninstallCommand,
    string SuccessExitCodes,
    int TimeoutMinutes,
    DetectionRule Detection);

public sealed record DesiredState(DateTime GeneratedAtUtc, IReadOnlyList<DesiredPackage> Packages);

/// <summary>Запись о программе из "Программы и компоненты".</summary>
public sealed record InstalledApp(
    string Key,
    string Name,
    string? Version,
    string? Publisher,
    string? InstallDate,
    string Scope);

public sealed record AgentHello(string MachineName, string? Domain, string OsVersion, string AgentVersion);

public sealed record AgentHelloResponse(int DeviceId, string Name);

public sealed record InventoryReport(IReadOnlyList<InstalledApp> Apps);

public sealed record StatusReport(
    int PackageId,
    int VersionId,
    DeploymentState State,
    int? ExitCode,
    string? Message,
    bool RebootRequired,
    DateTime TimeUtc);

public sealed record ReevaluateCommand(bool ResetFailures);

/// <summary>Предложение обновить сам агент. Offer = null — обновлять нечего.</summary>
public sealed record AgentUpdateMessage(AgentUpdateOffer? Offer);

public sealed record AgentUpdateOffer(int ReleaseId, string Version, string Sha256, long Size, int JitterSeconds);

public enum AgentUpdateState
{
    Downloading,
    Applying,
    Updated,
    RolledBack,
    Failed,
}

public sealed record AgentUpdateReport(string Version, AgentUpdateState State, string? Message);

public static class SseEvents
{
    public const string AgentUpdate = "agent-update";
    public const string DesiredState = "desired-state";
    public const string Reevaluate = "reevaluate";
    public const string InventoryRequest = "inventory-request";
}

public static class JsonDefaults
{
    public static readonly JsonSerializerOptions Options = Create();

    public static JsonSerializerOptions Create()
    {
        var o = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        o.Converters.Add(new JsonStringEnumConverter());
        return o;
    }
}

public static class VersionUtil
{
    /// <summary>Сравнивает версии вида 1.2.3.4 / 10.0.19045 / 2024.1-beta (по числовым сегментам).</summary>
    public static int Compare(string? a, string? b)
    {
        var pa = Parse(a);
        var pb = Parse(b);
        var n = Math.Max(pa.Count, pb.Count);
        for (var i = 0; i < n; i++)
        {
            var x = i < pa.Count ? pa[i] : 0;
            var y = i < pb.Count ? pb[i] : 0;
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    public static bool IsKnown(string? v) => !string.IsNullOrWhiteSpace(v) && v.Any(char.IsDigit);

    private static List<long> Parse(string? v)
    {
        var result = new List<long>();
        if (string.IsNullOrWhiteSpace(v)) return result;
        long cur = 0;
        var inNum = false;
        foreach (var ch in v)
        {
            if (char.IsAsciiDigit(ch))
            {
                cur = Math.Min(cur * 10 + (ch - '0'), long.MaxValue / 20);
                inNum = true;
            }
            else if (inNum)
            {
                result.Add(cur);
                cur = 0;
                inNum = false;
            }
        }
        if (inNum) result.Add(cur);
        while (result.Count > 1 && result[^1] == 0) result.RemoveAt(result.Count - 1);
        return result;
    }
}

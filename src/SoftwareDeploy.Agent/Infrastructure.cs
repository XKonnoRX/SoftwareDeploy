using System.Collections.Concurrent;
using System.Text;

namespace SoftwareDeploy.Agent;

public sealed class AgentOptions
{
    public const string Section = "Agent";

    /// <summary>Адрес сервера, например https://deploy.corp.local:5443</summary>
    public string ServerUrl { get; set; } = "";

    /// <summary>Папка данных агента: кэш пакетов, журналы, рабочие каталоги.</summary>
    public string DataDirectory { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "SoftwareDeploy");

    /// <summary>Плановая проверка соответствия (страховка; основные события приходят мгновенно).</summary>
    public int EvaluationIntervalMinutes { get; set; } = 60;

    /// <summary>Полный пересбор инвентаря (дополнительно к мгновенному отслеживанию реестра).</summary>
    public int InventoryIntervalMinutes { get; set; } = 15;

    /// <summary>Сколько раз автоматически повторять неудачную установку одной версии.</summary>
    public int MaxRetries { get; set; } = 5;

    /// <summary>Ходить на сервер через системный прокси (по умолчанию нет).</summary>
    public bool UseSystemProxy { get; set; }

    public string CacheDirectory => Path.Combine(DataDirectory, "Cache");
    public string LogDirectory => Path.Combine(DataDirectory, "Logs");
    public string WorkDirectory => Path.Combine(DataDirectory, "Work");
    public string UpdateDirectory => Path.Combine(DataDirectory, "Update");
}

/// <summary>Простой файловый логгер: %ProgramData%\SoftwareDeploy\Logs\agent-YYYYMMDD.log, хранение 14 дней.</summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly string _dir;
    private readonly object _lock = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();

    public FileLoggerProvider(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var f in Directory.GetFiles(dir, "agent-*.log"))
                if (File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddDays(-14)) File.Delete(f);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, c => new FileLogger(this, c));

    internal void Write(string line)
    {
        lock (_lock)
        {
            try { File.AppendAllText(Path.Combine(_dir, $"agent-{DateTime.Now:yyyyMMdd}.log"), line, Encoding.UTF8); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    public void Dispose() { }

    private sealed class FileLogger(FileLoggerProvider owner, string category) : ILogger
    {
        private readonly string _short = category[(category.LastIndexOf('.') + 1)..];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var sb = new StringBuilder();
            sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(' ')
              .Append(logLevel.ToString()[..4].ToUpperInvariant()).Append(' ')
              .Append(_short).Append(": ").Append(formatter(state, exception));
            if (exception != null) sb.Append(Environment.NewLine).Append(exception);
            sb.Append(Environment.NewLine);
            owner.Write(sb.ToString());
        }
    }
}

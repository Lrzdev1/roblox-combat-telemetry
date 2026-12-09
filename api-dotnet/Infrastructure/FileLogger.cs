using System.Collections.Concurrent;
using System.Text;

namespace CombatTelemetry.Infrastructure;

/// <summary>
/// Minimal rolling file logger. Release builds on Windows have no console window, so this is
/// the only place users can find logs (data dir/logs/app.log).
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private const long MaxBytes = 2 * 1024 * 1024;
    private readonly string _path;
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new();

    public FileLoggerProvider(string logDir)
    {
        Directory.CreateDirectory(logDir);
        _path = Path.Combine(logDir, "app.log");
    }

    public ILogger CreateLogger(string categoryName) =>
        _loggers.GetOrAdd(categoryName, name => new FileLogger(this, name));

    public void Dispose() => _loggers.Clear();

    internal void Write(string line)
    {
        lock (_gate)
        {
            try
            {
                var info = new FileInfo(_path);
                if (info.Exists && info.Length > MaxBytes)
                {
                    var old = _path + ".1";
                    File.Delete(old);
                    File.Move(_path, old);
                }

                File.AppendAllText(_path, line, Encoding.UTF8);
            }
            catch (IOException)
            {
                // Logging must never take the app down.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed class FileLogger(FileLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= LogLevel.Information &&
            !(category.StartsWith("Microsoft.", StringComparison.Ordinal) && logLevel < LogLevel.Warning) &&
            !(category.StartsWith("System.Net.Http", StringComparison.Ordinal) && logLevel < LogLevel.Warning);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var sb = new StringBuilder();
            sb.Append(DateTimeOffset.UtcNow.ToString("yyyy-MM-dd HH:mm:ss'Z'"))
              .Append(' ').Append(logLevel.ToString().ToUpperInvariant()[..4])
              .Append(' ').Append(category).Append(": ").Append(formatter(state, exception));
            if (exception is not null)
            {
                sb.Append(Environment.NewLine).Append(exception);
            }

            sb.Append(Environment.NewLine);
            provider.Write(sb.ToString());
        }
    }
}

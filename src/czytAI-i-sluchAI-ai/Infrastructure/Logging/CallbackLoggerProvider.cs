using Microsoft.Extensions.Logging;

namespace czytAI_i_sluchAI_ai.Infrastructure.Logging;

/// <summary>
/// Forwards formatted log lines to a callback. Knows nothing about WPF:
/// the caller decides where the lines go (a window, a file, a test).
/// </summary>
public sealed class CallbackLoggerProvider : ILoggerProvider
{
    private readonly Action<string> _write;
    private readonly LogLevel _minimumLevel;

    public CallbackLoggerProvider(Action<string> write, LogLevel minimumLevel = LogLevel.Information)
    {
        _write = write ?? throw new ArgumentNullException(nameof(write));
        _minimumLevel = minimumLevel;
    }

    public ILogger CreateLogger(string categoryName) => new CallbackLogger(this);

    public void Dispose()
    {
    }

    private sealed class CallbackLogger(CallbackLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel != LogLevel.None && logLevel >= provider._minimumLevel;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            var level = logLevel switch
            {
                LogLevel.Warning => "WARN",
                LogLevel.Error or LogLevel.Critical => "ERROR",
                _ => "INFO",
            };

            provider._write($"[{level}] {formatter(state, exception)}");
        }
    }
}

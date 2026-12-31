using System.Globalization;
using System.Text;
using MOSMOS.Infrastructure.Configuration;
using Microsoft.Extensions.Logging;

namespace MOSMOS.Infrastructure.Logging;

/// <summary>
/// Minimal thread-safe daily rolling file logger. It has no third-party logging dependency and never writes to
/// stdout/stderr, which keeps WPF applications from acquiring a console window.
/// </summary>
public sealed class FileLoggerProvider : ILoggerProvider
{
    private readonly MOSMOSPaths _paths;
    private readonly LogLevel _minimumLevel;
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private DateOnly _writerDate;
    private bool _disposed;

    public FileLoggerProvider(MOSMOSPaths paths, LogLevel minimumLevel = LogLevel.Information)
    {
        _paths = paths ?? throw new ArgumentNullException(nameof(paths));
        _minimumLevel = minimumLevel;
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            CloseWriter();
        }
    }

    internal bool IsEnabled(LogLevel level) =>
        !_disposed && level != LogLevel.None && level >= _minimumLevel;

    internal void Write(LogLevel level, string category, EventId eventId, string message, Exception? exception)
    {
        if (!IsEnabled(level))
        {
            return;
        }

        var now = DateTimeOffset.Now;
        var builder = new StringBuilder();
        builder.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
            .Append(" [")
            .Append(FormatLevel(level))
            .Append("] ")
            .Append(category)
            .Append(": ")
            .Append(message);

        if (eventId.Id != 0)
        {
            builder.Append(" (event ").Append(eventId.Id).Append(')');
        }

        if (exception is not null)
        {
            builder.AppendLine().Append(exception);
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                EnsureWriter(now);
                _writer!.WriteLine(builder.ToString());
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A broken log sink must not take down the app, but it must not be silent either. The failure is
                // reported to the debugger output and the file is reopened on the next write.
                System.Diagnostics.Debug.WriteLine($"MOSMOS file logging failed: {ex}");
                CloseWriter();
            }
        }
    }

    private void EnsureWriter(DateTimeOffset now)
    {
        var date = DateOnly.FromDateTime(now.DateTime);
        if (_writer is not null && _writerDate == date)
        {
            return;
        }

        CloseWriter();
        Directory.CreateDirectory(_paths.LogsDirectory);

        var stream = new FileStream(
            _paths.GetLogFilePath(now),
            FileMode.Append,
            FileAccess.Write,
            FileShare.ReadWrite);
        _writer = new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
        _writerDate = date;
    }

    private void CloseWriter()
    {
        if (_writer is null)
        {
            return;
        }

        try
        {
            _writer.Dispose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Debug.WriteLine($"MOSMOS log writer dispose failed: {ex}");
        }
        finally
        {
            _writer = null;
        }
    }

    private static string FormatLevel(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRACE",
        LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO",
        LogLevel.Warning => "WARN",
        LogLevel.Error => "ERROR",
        LogLevel.Critical => "CRITICAL",
        _ => level.ToString().ToUpperInvariant(),
    };

    private sealed class FileLogger : ILogger
    {
        private readonly FileLoggerProvider _provider;
        private readonly string _category;

        public FileLogger(FileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => _provider.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);

            if (!IsEnabled(logLevel))
            {
                return;
            }

            _provider.Write(logLevel, _category, eventId, formatter(state, exception), exception);
        }
    }
}

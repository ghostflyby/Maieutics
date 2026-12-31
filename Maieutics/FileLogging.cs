using System.Text;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace Maieutics;

/// <summary>
/// Opt-in file logging sink used by CI and local diagnostics. Production hosts stay console-only
/// unless <c>MAIEUTICS_LOG_DIR</c> is set, in which case <see cref="MaieuticsHost"/> registers this
/// provider and every record that passes the Microsoft.Extensions.Logging filter rules is queued for
/// append to <c>maieutics-{pid}.log</c> in that directory. The provider never filters by level itself and
/// does not rotate, truncate, or bound the file — retention is the operator's responsibility
/// (CI deletes nothing; artifacts expire after their configured retention days).
/// </summary>
/// <param name="logDirectory">Directory that receives the log file; created on demand.</param>
internal sealed class FileLoggerProvider(string logDirectory) : ILoggerProvider, IAsyncDisposable
{
    // ReadWrite sharing lets multiple in-process hosts (test runs) and a concurrent reader
    // hold the same file; each handle appends, so writers must not truncate on open.
    private const FileShare SharedAccess = FileShare.ReadWrite | FileShare.Delete;

    private readonly Lock _gate = new();
    private readonly StreamWriter _writer = OpenWriter(logDirectory);

    private readonly Channel<string> _records = Channel.CreateBounded<string>(new BoundedChannelOptions(2048)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private Task? _drain;
    private long _dropped;
    private bool _disposed;

    public ILogger CreateLogger(string categoryName) => new FileLogger(this, categoryName);

    public void Dispose() => Complete().GetAwaiter().GetResult();

    public ValueTask DisposeAsync() => new(Complete());

    private Task Complete()
    {
        Task drain;
        TaskCompletionSource? closeSignal = null;
        lock (_gate)
        {
            if (!_disposed)
            {
                _disposed = true;
                _records.Writer.TryComplete();
            }

            if (_drain is { } existing)
            {
                drain = existing;
            }
            else
            {
                closeSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                drain = _drain = closeSignal.Task;
            }
        }

        return closeSignal is not null ? DisposeDirectAsync(closeSignal) : drain;
    }

    private async Task DisposeDirectAsync(TaskCompletionSource signal)
    {
        try
        {
            await DisposeWriterQuietlyAsync().ConfigureAwait(false);
        }
        finally
        {
            signal.TrySetResult();
        }
    }

    private async Task DisposeWriterQuietlyAsync()
    {
        try
        {
            await _writer.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error)
        {
            Console.Error.WriteLine($"Maieutics file logging close failed ({error.GetType().Name}).");
        }
    }

    private async Task DrainAsync()
    {
        try
        {
            while (await _records.Reader.WaitToReadAsync().ConfigureAwait(false))
            {
                for (var count = 0; count < 128 && _records.Reader.TryRead(out var record); count++)
                    await _writer.WriteLineAsync(record).ConfigureAwait(false);
                long dropped;
                lock (_gate)
                {
                    dropped = _dropped;
                    _dropped = 0;
                }
                if (dropped != 0)
                    await _writer.WriteLineAsync($"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} Warning] Maieutics.FileLogging: Dropped {dropped} records because the file queue was full.").ConfigureAwait(false);
                await _writer.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (Exception error)
        {
            _records.Writer.TryComplete(error);
            Console.Error.WriteLine($"Maieutics file logging failed ({error.GetType().Name}).");
        }
        finally
        {
            await DisposeWriterQuietlyAsync().ConfigureAwait(false);
        }
    }

    private static StreamWriter OpenWriter(string logDirectory)
    {
        Directory.CreateDirectory(logDirectory);
        var path = Path.Combine(logDirectory, $"maieutics-{Environment.ProcessId}.log");
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, SharedAccess);
        // No BOM: append mode would re-emit it at every reopen point in the middle of the file.
        return new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    private void Write(LogLevel logLevel, string category, string message, Exception? exception)
    {
        var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {logLevel}] {category}: {message}";
        if (exception is not null) line += Environment.NewLine + exception;
        lock (_gate)
        {
            if (_disposed) return;
            _drain ??= Task.Run(DrainAsync);
            if (!_records.Writer.TryWrite(line)) _dropped++;
        }
    }

    /// <summary>Appends provider-formatted records for one category; scopes are not supported.</summary>
    private sealed class FileLogger(FileLoggerProvider provider, string categoryName) : ILogger
    {
        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc />
        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            ArgumentNullException.ThrowIfNull(formatter);
            provider.Write(logLevel, categoryName, formatter(state, exception), exception);
        }
    }
}

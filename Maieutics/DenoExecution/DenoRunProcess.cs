using System.Buffers;
using System.Diagnostics;
using System.Text;
using Maieutics.Permissions;
using Microsoft.Extensions.Logging;

namespace Maieutics.DenoExecution;

/// <summary>Generic supervised internal <c>deno run</c> child: launch, stdout/stderr drain with
/// bounded logging and optional stderr capture, completion observation, and graceful stop with
/// <c>Kill(true)</c> escalation. The REPL and plugin-host adapters keep their own module,
/// flag, and environment concerns and delegate the process plumbing here (ADR 0018 §8).</summary>
internal sealed class DenoRunProcess : IAsyncDisposable
{
    private const int DrainBufferCharacters = 4096;
    private const int MaximumLoggedCharactersPerStream = 32 * 1024;

    /// <summary>Bounds one logged child-output line so a child that never breaks lines still
    /// cannot emit a single oversized log record; the line flushes early at this length.</summary>
    private const int MaximumLoggedLineCharacters = 4096;

    /// <summary>The default total stop budget: the kill is immediate, so the budget bounds the
    /// final completion drain. Callers that need a different budget pass one to
    /// <see cref="Start"/>; layered shutdown paths compose their own total budget on top.</summary>
    internal static readonly TimeSpan DefaultStopBudget = TimeSpan.FromSeconds(10);

    private readonly Lock _gate = new();
    private readonly Process _process;
    private readonly string _processDescription;
    private readonly int _processId;
    private readonly ILogger _logger;
    private readonly TimeSpan _stopBudget;
    private readonly TaskCompletionSource<string>? _standardError;
    private int _exitCode = int.MinValue;
    private Task? _stopping;

    private DenoRunProcess(
        Process process,
        InternalDenoProcessKind kind,
        ILogger logger,
        TimeSpan stopBudget,
        TaskCompletionSource<string>? standardError,
        DenoPermissionBroker? broker,
        ChildSlotLease slot)
    {
        _process = process;
        _logger = logger;
        _stopBudget = stopBudget;
        _processDescription = Describe(kind);
        _processId = process.Id;
        _standardError = standardError;
        var stdoutDrain = DrainAsync(process.StandardOutput, "stdout", null);
        var stderrDrain = DrainAsync(process.StandardError, "stderr", standardError);
        ProcessExited = process.WaitForExitAsync();
        Completion = ObserveCompletionAsync(stdoutDrain, stderrDrain);
        if (slot.HasSlot)
        {
            // The test gate's live-child slot leaves with the child, on every exit
            // path (normal exit, stop, disposal): Completion observes the process's
            // end whichever way it happened, and it cannot complete before this
            // continuation is attached — if the child is already gone the
            // continuation runs immediately.
            _ = Completion.ContinueWith(
                static (_, state) => ((ChildSlotLease)state!).Dispose(),
                slot,
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }

        if (broker is not null)
        {
            // Retire the registration with the child, on every exit path (normal exit, stop,
            // failed start, disposal): Completion observes the process's end whichever way it
            // happened, and it cannot complete before this continuation is attached — if the
            // child is already gone the continuation runs immediately.
            //
            // Without this the slot outlives the child and the OS can recycle the pid: the
            // next child's RegisterPolicy would find that completed slot and silently no-op
            // (completing a completed source does nothing), leaving the new child evaluated
            // against the dead child's policy for its whole lifetime.
            _ = Completion.ContinueWith(
                static (_, state) =>
                {
                    var registration = (PolicyRegistration)state!;
                    registration.Broker.UnregisterProcess(registration.ProcessId);
                },
                new PolicyRegistration(broker, _processId),
                CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously,
                TaskScheduler.Default);
        }
    }

    internal int ProcessId => _processId;

    /// <summary>What a child's completion must retire from the permission broker: the policy
    /// registration is keyed by pid, so it has to leave with the process that owns it.</summary>
    private sealed record PolicyRegistration(DenoPermissionBroker Broker, int ProcessId);

    /// <summary>Observes the process exit independently of inherited stdout/stderr handles
    /// that surviving descendants may still hold open.</summary>
    internal Task ProcessExited { get; }

    internal Task Completion { get; }

    internal int? ExitCode
    {
        get
        {
            var value = Volatile.Read(ref _exitCode);
            return value == int.MinValue ? null : value;
        }
    }

    /// <summary>Captured stderr text (bounded to 32 KiB), or null when the caller did not request
    /// capture. The task completes when the stderr drain reaches EOF.</summary>
    internal Task<string>? StandardError => _standardError?.Task;

    public ValueTask DisposeAsync()
    {
        return new ValueTask(StopAsync());
    }

    internal static DenoRunProcess Start(
        ProcessStartInfo startInfo,
        InternalDenoProcessKind kind,
        ILogger logger,
        DenoPermissionBroker? broker = null,
        EffectivePolicy? policy = null,
        bool captureStandardError = false,
        TimeSpan? stopBudget = null,
        ChildSlotLease slot = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentNullException.ThrowIfNull(logger);
        var process = Process.Start(startInfo)
                      ?? throw new InvalidOperationException($"The {Describe(kind)} process could not be started.");
        // Register the policy immediately after spawn: the child can connect to the broker before
        // this call, but the broker's registration slot makes those first requests wait for the
        // policy instead of being denied by default (ADR 0018 §9 readiness invariant). A child
        // launched without a broker (the plugin host, which runs with full Deno permissions and
        // narrows its workers via worker options) skips registration.
        if (broker is not null)
        {
            ArgumentNullException.ThrowIfNull(policy);
            var effectivePolicy = policy.WorkingDirectory is null &&
                                  !string.IsNullOrWhiteSpace(startInfo.WorkingDirectory)
                ? policy with
                {
                    WorkingDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(startInfo.WorkingDirectory))
                }
                : policy;
            broker.RegisterPolicy(process.Id, effectivePolicy);
        }

        return new DenoRunProcess(
            process,
            kind,
            logger,
            stopBudget ?? DefaultStopBudget,
            captureStandardError
                ? new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously)
                : null,
            broker,
            slot);
    }

    internal Task StopAsync()
    {
        lock (_gate)
        {
            return _stopping ??= StopCoreAsync();
        }
    }

    private async Task StopCoreAsync()
    {
        await Task.Yield();
        try
        {
            if (!Completion.IsCompleted && !_process.HasExited) _process.Kill(true);
        }
        catch (Exception exception) when (exception is InvalidOperationException or ObjectDisposedException)
        {
            // The process exited between the check and the kill.
        }

        try
        {
            // One total budget for the stop: the kill already happened, so the budget bounds the
            // exit/drain observation. A re-parented grandchild holding an inherited stdout pipe
            // keeps the drain open forever; without the bound every StopAsync caller (plugin host
            // stop, REPL shutdown, session factory, DisposeAsync) would block indefinitely.
            await Completion.WaitAsync(_stopBudget).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // Abandon the completion deterministically: observe its eventual failure so nothing
            // surfaces as an unobserved task exception, log through the diagnostics channel, and
            // still dispose below so StopAsync always returns within its budget. ExitCode stays
            // unknown; the process object is the only resource this class owes a dispose.
            _ = Completion.ContinueWith(
                static completed => _ = completed.Exception,
                CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
            _logger.LogWarning(
                "{ProcessDescription} {ProcessId} did not drain within {Budget}; abandoning its completion.",
                _processDescription,
                _processId,
                _stopBudget);
        }
        catch
        {
            // Exit observation must not mask shutdown.
        }

        _process.Dispose();
    }

    /// <summary>Drains one child stream, emitting each output line at Debug under the
    /// per-stream character budget (the truncated-summary Debug marks the cut when the
    /// budget is spent). Lines split on CR/LF; a final partial line flushes at EOF, and a
    /// line longer than <see cref="MaximumLoggedLineCharacters" /> flushes early so one
    /// logged message stays bounded. The optional capture accumulates independently of the
    /// log budget and is returned to the caller unchanged.</summary>
    private async Task DrainAsync(
        TextReader reader,
        string streamName,
        TaskCompletionSource<string>? capturedOutput)
    {
        var buffer = ArrayPool<char>.Shared.Rent(DrainBufferCharacters);
        var loggingEnabled = _logger.IsEnabled(LogLevel.Debug);
        var remainingLogBudget = loggingEnabled ? MaximumLoggedCharactersPerStream : 0;
        var pendingLine = loggingEnabled ? new StringBuilder() : null;
        var truncatedLogged = false;
        var captured = capturedOutput is null ? null : new StringBuilder();

        void FlushLine(StringBuilder line)
        {
            if (line.Length == 0) return;

            _logger.LogDebug(
                "{ProcessDescription} {ProcessId} {StreamName}: {Line}",
                _processDescription,
                _processId,
                streamName,
                line.ToString());
            line.Clear();
        }

        try
        {
            while (true)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, DrainBufferCharacters)).ConfigureAwait(false);
                if (read == 0) break;

                if (captured is not null && captured.Length < MaximumLoggedCharactersPerStream)
                {
                    var count = Math.Min(read, MaximumLoggedCharactersPerStream - captured.Length);
                    captured.Append(buffer, 0, count);
                }

                if (pendingLine is not { } line) continue; // Debug disabled or the budget was spent.

                var segment = buffer.AsSpan(0, read);
                while (!segment.IsEmpty)
                {
                    var terminator = segment.IndexOfAny('\r', '\n');
                    var complete = terminator >= 0;
                    var lineLength = complete ? terminator : segment.Length;
                    while (lineLength > 0)
                    {
                        if (remainingLogBudget <= 0)
                        {
                            LogStreamSummary(streamName, truncated: true);
                            truncatedLogged = true;
                            break;
                        }

                        var taken = Math.Min(
                            Math.Min(lineLength, remainingLogBudget),
                            MaximumLoggedLineCharacters - line.Length);
                        line.Append(segment[..taken]);
                        remainingLogBudget -= taken;
                        segment = segment[taken..];
                        lineLength -= taken;
                        if (line.Length >= MaximumLoggedLineCharacters) FlushLine(line);
                    }

                    if (lineLength > 0) break; // truncated: the budget no longer covers the line

                    if (!complete) break; // the rest of the segment is a partial line

                    FlushLine(line);
                    segment = segment[1..]; // the terminator
                }

                if (truncatedLogged) pendingLine = null;
            }

            if (pendingLine is { } remainder)
            {
                FlushLine(remainder); // a final partial line without a terminator
                if (!truncatedLogged) LogStreamSummary(streamName, truncated: false);
            }
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException)
        {
            _logger.LogDebug(
                exception,
                "{ProcessDescription} {ProcessId} {StreamName} drain ended before EOF.",
                _processDescription,
                _processId,
                streamName);
        }
        finally
        {
            ArrayPool<char>.Shared.Return(buffer);
            capturedOutput?.TrySetResult(captured?.ToString() ?? string.Empty);
        }
    }

    private void LogStreamSummary(string streamName, bool truncated)
    {
        if (!_logger.IsEnabled(LogLevel.Debug)) return;

        _logger.LogDebug(
            truncated
                ? "{ProcessDescription} {ProcessId} {StreamName} logging was truncated after {CharacterLimit} characters; remaining output is still drained."
                : "{ProcessDescription} {ProcessId} {StreamName} drain completed.",
            _processDescription,
            _processId,
            streamName,
            MaximumLoggedCharactersPerStream);
    }

    private async Task ObserveCompletionAsync(Task stdoutDrain, Task stderrDrain)
    {
        await ProcessExited.ConfigureAwait(false);
        await Task.WhenAll(stdoutDrain, stderrDrain).ConfigureAwait(false);
        Volatile.Write(ref _exitCode, _process.ExitCode);
    }

    private static string Describe(InternalDenoProcessKind kind)
    {
        return kind switch
        {
            InternalDenoProcessKind.DenoRepl => "Deno REPL",
            InternalDenoProcessKind.PluginHost => "Plugin host",
            InternalDenoProcessKind.OutputRenderer => "Output renderer",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown internal Deno process kind.")
        };
    }
}

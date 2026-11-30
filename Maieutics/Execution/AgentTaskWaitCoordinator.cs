using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Maieutics.Agent;

namespace Maieutics.Execution;

internal sealed class AgentTaskWaitCoordinator(AgentRequestRegistry requests)
{
    private const int DefaultWaitMs = 60_000;
    private const int MaximumWaitMs = 120_000;
    private readonly byte[] _secret = RandomNumberGenerator.GetBytes(32);
    private readonly TimeProvider _clock = requests.Clock;

    internal long Deadline(AgentToolContext context, string uri, int? timeoutMs, string? continuation)
    {
        if (continuation is not null)
        {
            Span<byte> token = stackalloc byte[40];
            if (timeoutMs is not null || continuation.Length != 56 ||
                !Convert.TryFromBase64String(continuation, token, out var written) || written != token.Length)
                throw InvalidContinuation();
            var deadline = BinaryPrimitives.ReadInt64LittleEndian(token);
            if (!CryptographicOperations.FixedTimeEquals(token[8..], Sign(context.RunId, uri, deadline)))
                throw InvalidContinuation();
            return deadline;
        }

        if (timeoutMs is <= 0)
            throw new AgentToolException("task_invalid_arguments", "timeoutMs must be positive.");

        var timeout = TimeSpan.FromMilliseconds(Math.Min(timeoutMs ?? DefaultWaitMs, MaximumWaitMs));
        if (context.RemainingRunTime is { } remaining && remaining < timeout)
            timeout = remaining;
        return checked(_clock.GetTimestamp() + (long)(_clock.TimestampFrequency * Math.Max(0, timeout.TotalSeconds)));
    }

    internal async Task<TaskWaitValue> WaitAsync(
        AgentToolContext caller, string uri, long deadline,
        Func<CancellationToken, Task<TaskValue>> wait, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var remaining = Remaining(deadline);
        if (remaining <= TimeSpan.Zero)
            return new TaskWaitValue("timed-out", uri, null, false, null);

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var settlement = ObserveSettlementAsync(lifetime.Token);
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var observed = requests.Observe(caller.RunId);
                var pending = observed.ReadyAt is { } readyAt && readyAt <= deadline;
                if (settlement.IsCompleted)
                {
                    var result = await settlement.ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (result.At <= deadline)
                    {
                        if (pending) caller.ReturnControl?.Invoke();
                        return new TaskWaitValue("settled", uri, result.Value, pending, null);
                    }
                }

                if (pending)
                {
                    caller.ReturnControl?.Invoke();
                    return new TaskWaitValue("woken", uri, null, true, Encode(caller.RunId, uri, deadline));
                }

                remaining = Remaining(deadline);
                if (remaining <= TimeSpan.Zero)
                    return new TaskWaitValue("timed-out", uri, null, false, null);

                try
                {
                    await Task.WhenAny(settlement, observed.Changed).WaitAsync(remaining, _clock, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    // Recheck the source and any request admitted by the original deadline.
                }
            }
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            try
            {
                await settlement.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                // The wait was released before the underlying task settled.
            }
        }

        async Task<(TaskValue Value, long At)> ObserveSettlementAsync(CancellationToken token)
        {
            var result = await wait(token).ConfigureAwait(false);
            return (result, _clock.GetTimestamp());
        }
    }

    private TimeSpan Remaining(long deadline) => _clock.GetElapsedTime(_clock.GetTimestamp(), deadline);

    private string Encode(AgentRunId runId, string uri, long deadline)
    {
        Span<byte> token = stackalloc byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(token, deadline);
        Sign(runId, uri, deadline).CopyTo(token[8..]);
        return Convert.ToBase64String(token);
    }

    private byte[] Sign(AgentRunId runId, string uri, long deadline) =>
        HMACSHA256.HashData(_secret, Encoding.UTF8.GetBytes(FormattableString.Invariant($"{runId.Value:N}\n{deadline}\n{uri}")));

    private static AgentToolException InvalidContinuation() =>
        new("task_invalid_arguments", "Use the continuation from this run and task in place of timeoutMs.");
}

internal sealed record TaskWaitValue(
    string Outcome, string TaskUri, TaskValue? Terminal, bool RequestsPending, string? Continuation);

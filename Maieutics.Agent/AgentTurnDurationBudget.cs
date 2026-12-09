namespace Maieutics.Agent;

/// <summary>
///     One run's wall-clock budget. The clock runs only while the run works; a caller that
///     suspends it around a human wait (the approval gate or <c>request_input</c>) keeps the
///     remaining budget for the model and tool work instead of spending it on the review.
///     Pausing is re-entrant and idempotent, and the budget never re-arms once it expired.
/// </summary>
internal sealed class AgentTurnDurationBudget : IDisposable
{
    private readonly TimeProvider _clock;
    private readonly TimeSpan _limit;

    /// <summary>The duration timer; cancellation means the budget itself expired, not that
    /// the caller cancelled.</summary>
    private readonly CancellationTokenSource _duration = new();

    private readonly Lock _gate = new();
    private readonly CancellationTokenSource _linked;
    private long _activeSince;
    private int _disposeState;
    private TimeSpan _elapsed;
    private int _pauseDepth;
    private bool _paused;
    private ITimer? _timer;

    internal AgentTurnDurationBudget(TimeSpan limit, CancellationToken cancellationToken, TimeProvider? clock = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(limit, TimeSpan.Zero);
        _limit = limit;
        _clock = clock ?? TimeProvider.System;
        _linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _duration.Token);
        _activeSince = _clock.GetTimestamp();
        Arm(limit);
    }

    /// <summary>The token the run's model and tool loop observes: caller cancellation plus
    /// budget expiry.</summary>
    internal CancellationToken Token => _linked.Token;

    /// <summary>Whether the duration budget itself expired.</summary>
    internal bool IsExpired => _duration.IsCancellationRequested;

    /// <summary>The remaining work budget; zero once expired.</summary>
    internal TimeSpan Remaining
    {
        get
        {
            lock (_gate)
            {
                if (IsExpired) return TimeSpan.Zero;
                var elapsed = _elapsed + (_paused ? TimeSpan.Zero : _clock.GetElapsedTime(_activeSince));
                return elapsed >= _limit ? TimeSpan.Zero : _limit - elapsed;
            }
        }
    }

    /// <summary>Suspends budget accounting until the returned handle is disposed. Nested
    /// pauses are balanced; disposing a handle more than once is harmless.</summary>
    internal IDisposable Pause()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0 || IsExpired) return NoopPause.Instance;
            _pauseDepth++;
            if (_paused) return new ResumeHandle(this);
            _elapsed += _clock.GetElapsedTime(_activeSince);
            _paused = true;
            Disarm();
            return new ResumeHandle(this);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposeState, 1) != 0) return;
        lock (_gate) DisposeTimer();
        _linked.Dispose();
        _duration.Dispose();
    }

    private void Resume()
    {
        lock (_gate)
        {
            if (Volatile.Read(ref _disposeState) != 0) return;
            if (_pauseDepth == 0) return;
            _pauseDepth--;
            if (_pauseDepth != 0 || !_paused) return;
            _paused = false;
            if (IsExpired) return;
            _activeSince = _clock.GetTimestamp();
            var remaining = _elapsed >= _limit ? TimeSpan.Zero : _limit - _elapsed;
            Arm(remaining);
        }
    }

    private void DisposeTimer()
    {
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>Arms the duration timer off the gate. A zero remaining budget expires now;
    /// the callback only transitions the cancellation source, never user code.</summary>
    private void Arm(TimeSpan remaining)
    {
        DisposeTimer();
        if (remaining <= TimeSpan.Zero)
        {
            _duration.Cancel();
            return;
        }

        _timer = _clock.CreateTimer(
            static state =>
            {
                try
                {
                    if (state is CancellationTokenSource source) source.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // The owner disposed the budget after the timer fired; expiry is moot.
                }
            },
            _duration,
            remaining,
            Timeout.InfiniteTimeSpan);
    }

    private void Disarm()
    {
        DisposeTimer();
    }

    private sealed class ResumeHandle(AgentTurnDurationBudget owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0) owner.Resume();
        }
    }

    private sealed class NoopPause : IDisposable
    {
        internal static readonly NoopPause Instance = new();

        public void Dispose()
        {
        }
    }
}

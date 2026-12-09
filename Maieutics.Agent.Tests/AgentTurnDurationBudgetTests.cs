using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Agent.Tests;

/// <summary>The turn-duration budget suspends while a human wait runs and resumes with the
/// remaining work budget, so reviewing a diff can never consume the model/tool allowance.</summary>
public sealed class AgentTurnDurationBudgetTests
{
    [Fact]
    public void TheActiveBudgetExpiresAtItsLimit()
    {
        var clock = new FakeTimeProvider();
        using var budget = new AgentTurnDurationBudget(TimeSpan.FromSeconds(1), CancellationToken.None, clock);

        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(budget.IsExpired);
        Assert.Equal(TimeSpan.FromMilliseconds(1), budget.Remaining);

        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(budget.IsExpired);
        Assert.Equal(TimeSpan.Zero, budget.Remaining);
    }

    [Fact]
    public void APausedBudgetDoesNotExpire()
    {
        var clock = new FakeTimeProvider();
        using var budget = new AgentTurnDurationBudget(TimeSpan.FromSeconds(1), CancellationToken.None, clock);
        clock.Advance(TimeSpan.FromMilliseconds(900));

        using (budget.Pause())
        {
            clock.Advance(TimeSpan.FromMinutes(10));
            Assert.False(budget.IsExpired);
            Assert.Equal(TimeSpan.FromMilliseconds(100), budget.Remaining);
        }

        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.False(budget.IsExpired);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.True(budget.IsExpired);
    }

    [Fact]
    public void NestedPausesResumeOnlyWhenTheLastHandleIsDisposed()
    {
        var clock = new FakeTimeProvider();
        using var budget = new AgentTurnDurationBudget(TimeSpan.FromSeconds(1), CancellationToken.None, clock);

        var outer = budget.Pause();
        var inner = budget.Pause();
        clock.Advance(TimeSpan.FromMinutes(1));
        inner.Dispose();
        clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(budget.IsExpired, "one paused handle still suspends the budget");

        outer.Dispose();
        clock.Advance(TimeSpan.FromMilliseconds(999));
        Assert.False(budget.IsExpired);
        clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(budget.IsExpired);
    }

    [Fact]
    public void PausingAnExpiredBudgetKeepsItExpired()
    {
        var clock = new FakeTimeProvider();
        using var budget = new AgentTurnDurationBudget(TimeSpan.FromSeconds(1), CancellationToken.None, clock);
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.True(budget.IsExpired);

        using (budget.Pause())
        {
            clock.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.True(budget.IsExpired, "a resume must never re-arm an expired budget");
    }

    [Fact]
    public void TheLinkedTokenFollowsCallerCancellation()
    {
        using var caller = new CancellationTokenSource();
        using var budget = new AgentTurnDurationBudget(
            TimeSpan.FromSeconds(1),
            caller.Token,
            new FakeTimeProvider());

        Assert.False(budget.IsExpired);
        caller.Cancel();
        Assert.True(budget.Token.IsCancellationRequested);
        Assert.False(budget.IsExpired, "caller cancellation is not budget expiry");
    }
}

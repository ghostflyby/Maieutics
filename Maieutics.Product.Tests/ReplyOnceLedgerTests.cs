using Maieutics.Frontend;

namespace Maieutics.Product.Tests;

public sealed class ReplyOnceLedgerTests
{
    [Fact(Timeout = 60_000)]
    public async Task WaitersBlockOnTheSameScopeAndEmptyEntriesDisappear()
    {
        var ledger = new ReplyOnceLedger();
        var key = new ReplyOnceKey("reply", "assistant");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var first = await ledger.AcquireAsync(key, timeout.Token);
        var waiting = ledger.AcquireAsync(key, timeout.Token);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, ledger.EntryCount);

        using var cancellation = new CancellationTokenSource();
        var canceled = ledger.AcquireAsync(key, cancellation.Token);
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, ledger.EntryCount);

        first.Record(["load"]);
        first.Dispose();
        var second = await waiting.WaitAsync(timeout.Token);
        Assert.Equal(new[] { "load" }, second.Completed());
        Assert.Equal(1, ledger.EntryCount);
        second.Dispose();
        Assert.Equal(1, ledger.EntryCount);

        var emptyKey = new ReplyOnceKey("empty", "assistant");
        var empty = await ledger.AcquireAsync(emptyKey, timeout.Token);
        Assert.Equal(2, ledger.EntryCount);
        empty.Dispose();
        Assert.Equal(1, ledger.EntryCount);
    }

    [Fact(Timeout = 60_000)]
    public async Task RecordRejectsCapacityOverflowWithoutMutatingCompletedKeys()
    {
        var ledger = new ReplyOnceLedger();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var lease = await ledger.AcquireAsync(
            new ReplyOnceKey("capacity", "assistant"), timeout.Token);
        lease.Record(Enumerable.Range(0, 511).Select(index => $"k{index}"));
        var failure = Assert.Throws<FrontendFailureException>(() => lease.Record(["overflow", "more"]));
        Assert.Equal("render_unavailable", failure.Code);
        Assert.Equal(511, lease.Completed().Length);
        Assert.DoesNotContain("overflow", lease.Completed());
        Assert.DoesNotContain("more", lease.Completed());
        lease.Record(["k0", "new"]);
        Assert.Equal(512, lease.Completed().Length);
        lease.Dispose();
        Assert.Equal(1, ledger.EntryCount);
    }
}

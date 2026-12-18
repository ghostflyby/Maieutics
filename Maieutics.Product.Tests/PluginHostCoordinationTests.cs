using System.Net.WebSockets;
using Maieutics.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

public sealed class PluginHostCoordinationTests
{
    [Theory(Timeout = 30_000)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AScanSupersededOrCancelledBeforePublicationDoesNotSignalReload(bool superseded)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        await using var root = TempArea.Create("plugin-scan");
        using var generation = new CancellationTokenSource();
        using var reconcile = new SemaphoreSlim(1, 1);
        var gate = new Lock();
        var clock = new FakeTimeProvider();
        var logger = NullLogger.Instance;
        var approvals = new PluginApprovalCoordinator(gate, reconcile, [], root.Path,
            Path.Combine(root.Path, "approvals.json"), clock, logger, () => { }, _ => Task.CompletedTask);
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var change = new FileSystemEventArgs(WatcherChangeTypes.Changed, root.Path, "deno.json");
        Action interrupt = generation.Cancel;
        var watcher = new PluginWatcherReloadCoordinator(gate, new Lock(), root.Path, null,
            clock, logger, approvals, [], () =>
            {
                // The watcher is fully constructed before this callback runs; superseded mode replaces it.
                // ReSharper disable once AccessToModifiedClosure
                interrupt();
                scanned.TrySetResult();
                return false;
            }, (_, _, _) => Task.CompletedTask, () => false, () => Task.CompletedTask, () => null);
        if (superseded) interrupt = () => watcher.OnPluginFileChanged(this, change);
        watcher.Start(generation.Token);
        var applied = watcher.ReloadApplied;
        try
        {
            var registered = watcher.WatcherDebounceRegistered;
            watcher.OnPluginFileChanged(this, change);
            await registered.WaitAsync(deadline.Token);
            clock.Advance(PluginWatcherReloadCoordinator.PluginReloadDebounce);
            await scanned.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            await watcher.StopAsync(deadline.Token);
        }
        Assert.False(applied.IsCompleted);
    }

    [Fact(Timeout = 30_000)]
    public async Task AStalledReceiverCannotHoldShutdownPastItsBudget()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var socket = new StalledSocket();
        var connection = new PluginHostConnection(NullLogger.Instance);
        var attach = connection.AttachAsync(socket, deadline.Token, CancellationToken.None,
            () => true, _ => { }, () => { });
        try
        {
            var clock = new FakeTimeProvider();
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(30), clock);
            var wait = connection.WaitForDetachAsync(budget.Token);
            Assert.False(wait.IsCompleted);
            clock.Advance(TimeSpan.FromSeconds(30));
            await wait.WaitAsync(deadline.Token);
            Assert.False(attach.IsCompleted);
        }
        finally
        {
            socket.Release.TrySetResult();
            await attach.WaitAsync(deadline.Token);
        }
    }

    private sealed class StalledSocket : TestWebSocket
    {
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(
            Memory<byte> buffer, CancellationToken cancellationToken)
        {
            await Release.Task;
            return new ValueWebSocketReceiveResult(0, WebSocketMessageType.Close, true);
        }
    }
}

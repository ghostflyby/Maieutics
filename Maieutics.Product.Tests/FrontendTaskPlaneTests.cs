using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Execution;
using Maieutics.Frontend;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

/// <summary>The frontend task-plane routes over the real <see cref="TaskResourceProvider"/>:
/// session-scoped listing, single reads, and ownership-checked cancellation map onto the
/// provider's existing task semantics and typed codes.</summary>
[Collection(ProductIntegrationCollection.Name)]
public sealed class FrontendTaskPlaneTests
{
    private const string UnknownSession = "11111111111111111111111111111111";

    [Fact(Timeout = 30_000)]
    public async Task ListIsScopedToTheAddressedSession()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TaskPlaneFixture.StartAsync(token);
        var owner = fixture.Manager.Id;
        var other = fixture.Manager.StartNew();
        var mine = await fixture.StartOneShotAsync(owner, token);
        var theirs = await fixture.StartOneShotAsync(other, token);

        var entries = await fixture.GetTasksAsync(owner, token);
        var single = Assert.Single(entries);
        Assert.Equal(mine.Uri, single.GetProperty("uri").GetString());
        Assert.Equal("terminal", single.GetProperty("kind").GetString());
        Assert.Equal("working", single.GetProperty("status").GetString());
        Assert.Equal(
            owner.Value.ToString("N"),
            single.GetProperty("terminal").GetProperty("agentSessionId").GetString());
        Assert.Equal(
            mine.Result.SessionId,
            single.GetProperty("terminal").GetProperty("sessionId").GetString());

        var theirsOnly = await fixture.GetTasksAsync(other, token);
        Assert.Equal(theirs.Uri, Assert.Single(theirsOnly).GetProperty("uri").GetString());
    }

    [Fact(Timeout = 30_000)]
    public async Task SingleReadRejectsMalformedSegmentsAndMissingTasks()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TaskPlaneFixture.StartAsync(token);
        var owner = fixture.Manager.Id;
        var oneShot = await fixture.StartOneShotAsync(owner, token);

        using var read = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{owner.Value:N}/tasks/terminal/{oneShot.Result.SessionId}", token);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var snapshot = await read.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal(oneShot.Uri, snapshot.GetProperty("uri").GetString());
        Assert.Equal("working", snapshot.GetProperty("status").GetString());

        using var missing = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{owner.Value:N}/tasks/terminal/{Guid.NewGuid():N}", token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("resource_not_found", await ErrorCodeAsync(missing, token));

        using var malformedKind = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{owner.Value:N}/tasks/{Uri.EscapeDataString("not a kind")}/{oneShot.Result.SessionId}",
            token);
        Assert.Equal(HttpStatusCode.BadRequest, malformedKind.StatusCode);
        Assert.Equal("resource_invalid_uri", await ErrorCodeAsync(malformedKind, token));

        using var malformedId = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{owner.Value:N}/tasks/terminal/{Uri.EscapeDataString("bad id")}",
            token);
        Assert.Equal(HttpStatusCode.BadRequest, malformedId.StatusCode);
        Assert.Equal("resource_invalid_uri", await ErrorCodeAsync(malformedId, token));
    }

    [Fact(Timeout = 30_000)]
    public async Task CancelEnforcesOwnershipAndIsIdempotentOnSettledTasks()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TaskPlaneFixture.StartAsync(token);
        var owner = fixture.Manager.Id;
        var other = fixture.Manager.StartNew();
        var oneShot = await fixture.StartOneShotAsync(owner, token);

        using var foreign = await fixture.PostCancelAsync(other, oneShot.Uri, token);
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.Equal("task_forbidden", await ErrorCodeAsync(foreign, token));

        using var malformed = await fixture.PostCancelAsync(owner, "not a task uri", token);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal("resource_invalid_uri", await ErrorCodeAsync(malformed, token));

        using var foreignScheme = await fixture.PostCancelAsync(owner, "https://example.com/heap", token);
        Assert.Equal(HttpStatusCode.BadRequest, foreignScheme.StatusCode);
        Assert.Equal("resource_invalid_uri", await ErrorCodeAsync(foreignScheme, token));

        using var missing = await fixture.PostCancelAsync(
            owner, $"task://terminal/{owner.Value:N}/{Guid.NewGuid():N}", token);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("resource_not_found", await ErrorCodeAsync(missing, token));

        // A naturally settled task is already terminal: cancelling it answers its terminal
        // snapshot unchanged, so a repeated cancel is idempotent.
        fixture.SettleLatestOneShot();
        using var settled = await fixture.PostCancelAsync(owner, oneShot.Uri, token);
        Assert.Equal(HttpStatusCode.OK, settled.StatusCode);
        Assert.Equal("complete", await StatusAsync(settled, token));
        using var again = await fixture.PostCancelAsync(owner, oneShot.Uri, token);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("complete", await StatusAsync(again, token));

        var working = await fixture.StartOneShotAsync(owner, token);
        using var cancelled = await fixture.PostCancelAsync(owner, working.Uri, token);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal("cancel", await StatusAsync(cancelled, token));
    }

    [Fact(Timeout = 30_000)]
    public async Task PathIdentifierRouteReadsAndCancelsInsideTheAddressedSession()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TaskPlaneFixture.StartAsync(token);
        var owner = fixture.Manager.Id;
        var other = fixture.Manager.StartNew();
        var oneShot = await fixture.StartOneShotAsync(owner, token);

        using var read = await fixture.GetTaskAsync(owner, oneShot.Result.SessionId, token);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        var snapshot = await read.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal(oneShot.Uri, snapshot.GetProperty("uri").GetString());
        Assert.Equal("working", snapshot.GetProperty("status").GetString());

        using var foreign = await fixture.GetTaskAsync(other, oneShot.Result.SessionId, token);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("resource_not_found", await ErrorCodeAsync(foreign, token));

        using var cancelled = await fixture.PostTaskCancelAsync(owner, oneShot.Result.SessionId, token);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);
        Assert.Equal("cancel", await StatusAsync(cancelled, token));
    }

    [Fact(Timeout = 30_000)]
    public async Task PathIdentifierRouteAnswersTypedErrorsForUnknownSessionsAndIds()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TaskPlaneFixture.StartAsync(token);
        var owner = fixture.Manager.Id;
        var taskId = Guid.NewGuid().ToString("N");

        using var unknownSessionRead = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{UnknownSession}/tasks/{taskId}", token);
        Assert.Equal(HttpStatusCode.NotFound, unknownSessionRead.StatusCode);
        Assert.Equal("not_found", await ErrorCodeAsync(unknownSessionRead, token));

        using var unknownSessionCancel = await fixture.Client.PostAsync(
            $"/v1/agent/sessions/{UnknownSession}/tasks/{taskId}", null, token);
        Assert.Equal(HttpStatusCode.NotFound, unknownSessionCancel.StatusCode);
        Assert.Equal("not_found", await ErrorCodeAsync(unknownSessionCancel, token));

        using var unknownTask = await fixture.GetTaskAsync(owner, taskId, token);
        Assert.Equal(HttpStatusCode.NotFound, unknownTask.StatusCode);
        Assert.Equal("resource_not_found", await ErrorCodeAsync(unknownTask, token));

        using var malformed = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{owner.Value:N}/tasks/{Uri.EscapeDataString("bad id")}", token);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);
        Assert.Equal("resource_invalid_uri", await ErrorCodeAsync(malformed, token));
    }

    [Fact(Timeout = 30_000)]
    public async Task UnknownSessionsAnswerNotFoundBeforeTaskLogic()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TaskPlaneFixture.StartAsync(token);
        var taskId = Guid.NewGuid().ToString("N");

        using var list = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{UnknownSession}/tasks", token);
        Assert.Equal(HttpStatusCode.NotFound, list.StatusCode);
        Assert.Equal("not_found", await ErrorCodeAsync(list, token));

        using var read = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{UnknownSession}/tasks/terminal/{taskId}", token);
        Assert.Equal(HttpStatusCode.NotFound, read.StatusCode);
        Assert.Equal("not_found", await ErrorCodeAsync(read, token));

        using var cancel = await fixture.PostCancelAsync(
            UnknownSession, $"task://terminal/{UnknownSession}/{taskId}", token);
        Assert.Equal(HttpStatusCode.NotFound, cancel.StatusCode);
        Assert.Equal("not_found", await ErrorCodeAsync(cancel, token));
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken token)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        return body.GetProperty("code").GetString();
    }

    private static async Task<string?> StatusAsync(HttpResponseMessage response, CancellationToken token)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        return body.GetProperty("status").GetString();
    }

    private sealed class TaskPlaneFixture : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly FrontendHost _host;
        private readonly TemporaryWorkspace _workspace;
        private readonly TrackingTerminalProcessFactory _processes;

        private TaskPlaneFixture(
            WebApplication application,
            FrontendHost host,
            MaieuticsAgentSessionManager manager,
            TerminalRegistry terminals,
            TemporaryWorkspace workspace,
            TrackingTerminalProcessFactory processes,
            FrontendOptions options)
        {
            _application = application;
            _host = host;
            _workspace = workspace;
            _processes = processes;
            Manager = manager;
            Terminals = terminals;
            Client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{options.Port}") };
            Client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", options.Token);
        }

        internal MaieuticsAgentSessionManager Manager { get; }

        private TerminalRegistry Terminals { get; }

        internal HttpClient Client { get; }

        internal async Task<(TerminalRunResult Result, string Uri)> StartOneShotAsync(
            AgentSessionId owner,
            CancellationToken cancellationToken)
        {
            var result = await Terminals.RunOnceAsync(
                owner,
                "sh",
                ["-c", "sleep 60"],
                TimeSpan.FromMilliseconds(200),
                new TerminalSnapshotRequest(),
                cancellationToken);
            Assert.False(result.Settled);
            return (result, result.TaskUri ?? throw new InvalidOperationException(
                "The timed-out one-shot did not expose a task URI."));
        }

        internal void SettleLatestOneShot()
        {
            var process = _processes.Latest;
            process.EndOfOutput();
            process.RaiseExited(0);
        }

        internal async Task<JsonElement[]> GetTasksAsync(AgentSessionId sessionId, CancellationToken token)
        {
            using var response = await Client.GetAsync(
                $"/v1/agent/sessions/{sessionId.Value:N}/tasks", token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
            return [.. body.EnumerateArray()];
        }

        internal Task<HttpResponseMessage> PostCancelAsync(AgentSessionId sessionId, string uri, CancellationToken token)
        {
            return PostCancelAsync(sessionId.Value.ToString("N"), uri, token);
        }

        internal Task<HttpResponseMessage> GetTaskAsync(
            AgentSessionId sessionId,
            string taskId,
            CancellationToken token)
        {
            return Client.GetAsync(
                $"/v1/agent/sessions/{sessionId.Value:N}/tasks/{Uri.EscapeDataString(taskId)}", token);
        }

        internal Task<HttpResponseMessage> PostTaskCancelAsync(
            AgentSessionId sessionId,
            string taskId,
            CancellationToken token)
        {
            return Client.PostAsync(
                $"/v1/agent/sessions/{sessionId.Value:N}/tasks/{Uri.EscapeDataString(taskId)}", null, token);
        }

        internal Task<HttpResponseMessage> PostCancelAsync(string sessionId, string uri, CancellationToken token)
        {
            return Client.PostAsJsonAsync(
                $"/v1/agent/sessions/{sessionId}/tasks/cancel", new { uri }, token);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _host.DisposeAsync();
            await Manager.DisposeAsync();
            await Terminals.DisposeAsync();
            try
            {
                await _application.StopAsync(cleanup.Token);
            }
            finally
            {
                await _application.DisposeAsync();
                _workspace.Dispose();
            }
        }

        internal static async Task<TaskPlaneFixture> StartAsync(CancellationToken cancellationToken)
        {
            var workspace = TemporaryWorkspace.Create();
            var processes = new TrackingTerminalProcessFactory();
            var terminals = new TerminalRegistry(
                SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)),
                new TerminalOptions { SettleTimeout = TimeSpan.FromMilliseconds(30) },
                processes,
                NullLogger<TerminalSession>.Instance,
                TestPermissionPolicies.Unconfigured(),
                TestPermissionPolicies.ProcessSandboxOff());
            var manager = new MaieuticsAgentSessionManager(
                new FixedProfileProvider(new AgentRunProfile(
                    new StubChatClient(), new AgentSessionOptions())),
                familiesRoot: null,
                storeFactory: null,
                NullLogger<MaieuticsAgentSessionManager>.Instance);
            var service = new FrontendSessionService(
                manager,
                MaieuticsCommandExecutor.CreateForTesting(sessionManager: manager),
                new FrontendDenoReplPresentationRouter(),
                NullLogger<FrontendSessionService>.Instance, new SearchTextProjector());
            var turnQueue = new FrontendTurnQueue(
                service, manager, NullLogger<FrontendTurnQueue>.Instance);
            var taskResources = new TaskResourceProvider(
                [new TerminalTaskResourceSource(terminals)]);

            var options = FrontendOptions.Create(Path.Combine(
                Path.GetTempPath(), $"maieutics-frontend-tasks-{Guid.NewGuid():N}.json"));
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, options.Port));
            var application = builder.Build();
            var host = FrontendHost.CreateForTesting(
                options,
                service,
                turnQueue,
                NullLogger<FrontendHost>.Instance,
                taskResources: taskResources);
            host.MapEndpoints(application);
            await application.StartAsync(cancellationToken);
            return new TaskPlaneFixture(
                application, host, manager, terminals, workspace, processes, options);
        }
    }

    /// <summary>Returns one fake terminal process per start so concurrent one-shots never
    /// share a pty stream, and exposes the most recently started one for settling.</summary>
    private sealed class TrackingTerminalProcessFactory : ITerminalProcessFactory
    {
        private readonly Lock _gate = new();
        private readonly List<FakeTerminalProcess> _processes = [];

        public ITerminalProcess Start(
            string shell,
            IReadOnlyList<string> arguments,
            string workingDirectory,
            IReadOnlyDictionary<string, string?> environment,
            int columns,
            int rows)
        {
            var process = new FakeTerminalProcess();
            lock (_gate) _processes.Add(process);
            return process;
        }

        internal FakeTerminalProcess Latest
        {
            get
            {
                lock (_gate) return _processes[^1];
            }
        }
    }
}

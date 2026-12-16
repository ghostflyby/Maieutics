using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Control;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Permissions;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

/// <summary>The control channel's model-orchestration endpoints (ADR 0031): spawn, bounded
/// wait, and cancel, scoped to the calling Deno process's owning Agent session.</summary>
public sealed class ModelOrchestrationEndpointTests
{
    [Fact(Timeout = 30_000)]
    public async Task SpawnWaitAndCancelRoundTripThroughTheControlChannel()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control-host test harness rides a Unix domain socket.");

        var harness = await CreateHarnessAsync(TestContext.Current.CancellationToken);
        await using (harness.Application)
        {
            var spawn = await harness.SendJsonAsync(
                "POST",
                "/v1/model/subagents?session=test-session",
                """{"version":1,"input":"orchestrated task","sessionId":"test-session"}""",
                TestContext.Current.CancellationToken);
            Assert.Equal(200, spawn.StatusCode);
            var handle = JsonDocument.Parse(spawn.Body).RootElement;
            Assert.False(string.IsNullOrWhiteSpace(handle.GetProperty("childSessionId").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(handle.GetProperty("runId").GetString()));
            Assert.StartsWith("task://agent/", handle.GetProperty("taskUri").GetString() ?? throw new InvalidOperationException("the assertion subject is null"));
            var runId = handle.GetProperty("runId").GetString()!;

            var wait = await harness.SendJsonAsync(
                "GET",
                $"/v1/model/subagents/{runId}?session=test-session&timeoutMs=10000",
                null,
                TestContext.Current.CancellationToken);
            Assert.Equal(200, wait.StatusCode);
            var result = JsonDocument.Parse(wait.Body).RootElement;
            Assert.Equal("complete", result.GetProperty("status").GetString());
            Assert.Equal("done", result.GetProperty("report").GetString());
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task GenericTaskPlaneWaitsAndCancelsByUri()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control-host test harness rides a Unix domain socket.");

        var harness = await CreateHarnessAsync(TestContext.Current.CancellationToken);
        await using (harness.Application)
        {
            var spawn = await harness.SendJsonAsync(
                "POST",
                "/v1/model/subagents?session=test-session",
                """{"version":1,"input":"orchestrated task","sessionId":"test-session"}""",
                TestContext.Current.CancellationToken);
            var runId = JsonDocument.Parse(spawn.Body).RootElement.GetProperty("runId").GetString()!;
            var owner = harness.Manager.Id.Value.ToString("N");
            var taskUri = $"task://agent/{owner}/{runId}";

            var wait = await harness.SendJsonAsync(
                "GET",
                $"/v1/tasks?uri={Uri.EscapeDataString(taskUri)}&timeoutMs=10000",
                null,
                TestContext.Current.CancellationToken);
            Assert.Equal(200, wait.StatusCode);
            var snapshot = JsonDocument.Parse(wait.Body).RootElement;
            Assert.Equal("agent", snapshot.GetProperty("kind").GetString());
            Assert.Equal("complete", snapshot.GetProperty("status").GetString());
            Assert.Equal("done", snapshot.GetProperty("agent").GetProperty("report").GetString());

            var cancel = await harness.SendJsonAsync(
                "POST",
                "/v1/tasks/cancel?session=test-session",
                $$"""{"uri":"{{taskUri}}","sessionId":"test-session"}""",
                TestContext.Current.CancellationToken);
            Assert.Equal(200, cancel.StatusCode);
            Assert.Equal("complete", JsonDocument.Parse(cancel.Body).RootElement.GetProperty("status").GetString());

            var unknown = await harness.SendJsonAsync(
                "GET",
                $"/v1/tasks?uri={Uri.EscapeDataString($"task://agent/{owner}/{Guid.NewGuid():N}")}&timeoutMs=200",
                null,
                TestContext.Current.CancellationToken);
            Assert.Equal(404, unknown.StatusCode);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task GenericTaskPlaneAddressesTerminalOneShotsAndValidatesRequests()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control-host test harness rides a Unix domain socket.");

        var harness = await CreateHarnessAsync(TestContext.Current.CancellationToken);
        await using (harness.Application)
        {
            var oneShot = await harness.Terminals.RunOnceAsync(
                harness.Manager.Id,
                "sh",
                ["-c", "sleep 60"],
                TimeSpan.FromMilliseconds(200),
                new TerminalSnapshotRequest(),
                TestContext.Current.CancellationToken);
            Assert.False(oneShot.Settled);
            Assert.StartsWith("task://terminal/", oneShot.TaskUri ?? throw new InvalidOperationException("the assertion subject is null"));

            // Waiting on a task that has not reached a terminal state times out at the
            // requested bound instead of returning a mid-flight snapshot.
            var notSettled = await harness.SendJsonAsync(
                "GET",
                $"/v1/tasks?uri={Uri.EscapeDataString(oneShot.TaskUri!)}&timeoutMs=1",
                null,
                TestContext.Current.CancellationToken);
            Assert.Equal(408, notSettled.StatusCode);
            Assert.Contains("task_wait_timeout", notSettled.Body);

            var invalidWait = await harness.SendJsonAsync(
                "GET",
                $"/v1/tasks?uri={Uri.EscapeDataString("https://example.com/heap")}&timeoutMs=100",
                null,
                TestContext.Current.CancellationToken);
            Assert.Equal(400, invalidWait.StatusCode);

            var invalidCancel = await harness.SendJsonAsync(
                "POST",
                "/v1/tasks/cancel?session=test-session",
                """{"uri":"file:///etc/hosts","sessionId":"test-session"}""",
                TestContext.Current.CancellationToken);
            Assert.Equal(400, invalidCancel.StatusCode);

            harness.Process.EndOfOutput();
            harness.Process.RaiseExited(0);
            var settled = await harness.SendJsonAsync(
                "GET",
                $"/v1/tasks?uri={Uri.EscapeDataString(oneShot.TaskUri!)}&timeoutMs=10000",
                null,
                TestContext.Current.CancellationToken);
            Assert.Equal(200, settled.StatusCode);
            var final = JsonDocument.Parse(settled.Body).RootElement;
            Assert.Equal("terminal", final.GetProperty("kind").GetString());
            Assert.Equal("complete", final.GetProperty("status").GetString());
            Assert.Equal(0, final.GetProperty("terminal").GetProperty("exitCode").GetInt32());
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task WaitAndCancelRejectUnknownRunsAndUnownedSessions()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control-host test harness rides a Unix domain socket.");

        var harness = await CreateHarnessAsync(TestContext.Current.CancellationToken);
        await using (harness.Application)
        {
            var unknown = Guid.NewGuid().ToString("N");
            var wait = await harness.SendJsonAsync(
                "GET",
                $"/v1/model/subagents/{unknown}?session=test-session&timeoutMs=200",
                null,
                TestContext.Current.CancellationToken);
            Assert.Equal(404, wait.StatusCode);
            Assert.Contains("resource_not_found", wait.Body);

            var unowned = await harness.SendJsonAsync(
                "POST",
                $"/v1/model/subagents/{unknown}/cancel?session=not-registered",
                null,
                TestContext.Current.CancellationToken);
            Assert.Equal(401, unowned.StatusCode);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task SpawnProfileAppliesInstructionsAndRejectsUnknownOrDisabledProfiles()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control-host test harness rides a Unix domain socket.");
        var token = TestContext.Current.CancellationToken;
        var registry = SubagentProfileTestSupport.CreateRegistry(
            new SubagentProfileOverride(
                "researcher",
                Enabled: true,
                Description: "Researcher.",
                Instructions: "PROFILE INSTRUCTIONS",
                Tools: null,
                ExcludeTools: null,
                MaxTurnDurationSeconds: 60,
                MaxDepth: 1),
            new SubagentProfileOverride(
                "disabled",
                Enabled: false,
                Description: "Disabled.",
                Instructions: "DISABLED INSTRUCTIONS",
                Tools: null,
                ExcludeTools: null,
                MaxTurnDurationSeconds: 60,
                MaxDepth: 1));
        var client = new ScriptedChatClient((_, _) => StreamAsync("done"));
        var harness = await CreateHarnessAsync(token, profiles: registry, client: client);
        await using (harness.Application)
        {
            var spawn = await harness.SendJsonAsync(
                "POST",
                "/v1/model/subagents?session=test-session",
                """
                {"version":1,"input":"orchestrated task","sessionId":"test-session",
                 "profile":"researcher","instructions":"CALLER INSTRUCTIONS"}
                """,
                token);
            Assert.Equal(200, spawn.StatusCode);
            var runId = JsonDocument.Parse(spawn.Body).RootElement.GetProperty("runId").GetString();
            var wait = await harness.SendJsonAsync(
                "GET",
                $"/v1/model/subagents/{runId}?session=test-session&timeoutMs=10000",
                null,
                token);
            Assert.Equal(200, wait.StatusCode);
            var childText = string.Join("\n", client.Requests[0]
                .SelectMany(static message => message.Contents)
                .OfType<TextContent>()
                .Select(static content => content.Text));
            Assert.Contains("PROFILE INSTRUCTIONS", childText);
            Assert.Contains("CALLER INSTRUCTIONS", childText);

            foreach (var profile in new[] { "missing", "disabled" })
            {
                var rejected = await harness.SendJsonAsync(
                    "POST",
                    "/v1/model/subagents?session=test-session",
                    $$"""
                      {"version":1,"input":"task","sessionId":"test-session","profile":"{{profile}}"}
                      """,
                    token);
                Assert.Equal(400, rejected.StatusCode);
                Assert.Contains("agent_spawn_invalid_arguments", rejected.Body);
            }
        }
    }

    private static async Task<Harness> CreateHarnessAsync(
        CancellationToken cancellationToken,
        SubagentProfileRegistry? profiles = null,
        IChatClient? client = null)
    {
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var buffer = new SubagentEventBuffer();
        var overrides = new PermissionOverrideRegistry();
        var scripted = client ?? new ScriptedChatClient((_, _) => StreamAsync("done"));
        var subagents = new AgentSubagentOptions
        {
            MaxDepth = 1,
            MaxDetachedChildren = 4,
            EventSink = buffer
        };
        var manager = new MaieuticsAgentSessionManager(
            new FixedProfileProvider(new AgentRunProfile(scripted, new AgentSessionOptions())),
            familiesRoot: null,
            storeFactory: null,
            NullLogger<MaieuticsAgentSessionManager>.Instance,
            subagents: subagents);
        var terminalProcess = new FakeTerminalProcess();
        var terminals = new TerminalRegistry(
            Workspace.Create(Directory.GetCurrentDirectory(), Directory.GetCurrentDirectory()),
            new TerminalOptions { SettleTimeout = TimeSpan.FromMilliseconds(30) },
            new FakeTerminalProcessFactory(terminalProcess),
            NullLogger<TerminalSession>.Instance,
            TestPermissionPolicies.Unconfigured(),
            TestPermissionPolicies.ProcessSandboxOff());
        var taskResources = new TaskResourceProvider(
        [
            new AgentTaskResourceSource(
                sessionId => manager.IsLive(sessionId) && manager.RuntimeSession(sessionId) is { } live
                    ? live
                    : null,
                () => [manager.Id]),
            new TerminalTaskResourceSource(terminals)
        ]);
        var surface = new ModelOrchestrationSurface(
            () => manager,
            _ => manager.Id,
            () => new AgentSessionOptions { Subagents = subagents },
            () => [],
            () => overrides,
            profiles is null ? null : () => profiles)
        {
            TaskResources = () => taskResources
        };
        var socketPath = ReplControlHost.CreateSocketPath();
        var host = new ReplControlHost(
            socketPath,
            registry,
            NullLogger<ReplControlHost>.Instance,
            orchestration: surface);
        var application = await ReplControlTestHost.StartAsync(socketPath, host, cancellationToken);
        return new Harness(application, host, manager, terminals, terminalProcess);
    }

    private static async IAsyncEnumerable<ChatResponseUpdate> StreamAsync(string text)
    {
        await Task.Yield();
        yield return new ChatResponseUpdate(ChatRole.Assistant, text);
    }

    private sealed class Harness(
        WebApplication application,
        ReplControlHost host,
        MaieuticsAgentSessionManager manager,
        TerminalRegistry terminals,
        FakeTerminalProcess terminalProcess) : IAsyncDisposable
    {
        internal WebApplication Application { get; } = application;

        internal ReplControlHost Host { get; } = host;

        internal MaieuticsAgentSessionManager Manager { get; } = manager;

        internal TerminalRegistry Terminals { get; } = terminals;

        internal FakeTerminalProcess Process { get; } = terminalProcess;

        internal async Task<(int StatusCode, string Body)> SendJsonAsync(
            string method,
            string path,
            string? body,
            CancellationToken cancellationToken)
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await socket.ConnectAsync(
                new UnixDomainSocketEndPoint(Host.SocketPath),
                cancellationToken).ConfigureAwait(false);
            var payload = body ?? string.Empty;
            var headers = method == "POST"
                ? $"{method} {path} HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(payload)}\r\nConnection: close\r\n\r\n{payload}"
                : $"{method} {path} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n";
            await socket.SendAsync(
                Encoding.ASCII.GetBytes(headers),
                SocketFlags.None,
                cancellationToken).ConfigureAwait(false);
            var raw = await ReadUntilEndAsync(socket, cancellationToken).ConfigureAwait(false);
            var separator = raw.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var status = raw[..separator].Split('\r')[0];
            var statusCode = int.Parse(status.Split(' ')[1], System.Globalization.CultureInfo.InvariantCulture);
            // Kestrel answers without a content length, so the body arrives chunked; the
            // JSON payload sits between the size lines.
            var bodyText = raw[(separator + 4)..];
            var payloadStart = bodyText.IndexOf('{');
            var payloadEnd = bodyText.LastIndexOf('}');
            if (payloadStart >= 0 && payloadEnd > payloadStart)
                bodyText = bodyText.Substring(payloadStart, payloadEnd - payloadStart + 1);
            return (statusCode, bodyText);
        }

        private static async Task<string> ReadUntilEndAsync(Socket socket, CancellationToken cancellationToken)
        {
            var buffer = new byte[64 * 1024];
            var builder = new StringBuilder();
            while (true)
            {
                var received = await socket.ReceiveAsync(
                    buffer.AsMemory(),
                    SocketFlags.None,
                    cancellationToken).ConfigureAwait(false);
                if (received == 0) break;
                builder.Append(Encoding.UTF8.GetString(buffer, 0, received));
            }

            return builder.ToString();
        }

        public async ValueTask DisposeAsync()
        {
            Manager.Dispose();
            await Terminals.DisposeAsync().ConfigureAwait(false);
            await Application.DisposeAsync().ConfigureAwait(false);
        }
    }
}

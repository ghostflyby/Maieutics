using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Maieutics.Control;
using Maieutics.Execution;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class ReplControlHostTests
{
    private const string DenoControlClientScript = """
                                                   const socketPath = Deno.args[0];
                                                   const client = Deno.createHttpClient({ proxy: { transport: "unix", path: socketPath } });

                                                   async function waitForHealth() {
                                                     for (let i = 0; i < 200; i++) {
                                                       try {
                                                         const res = await fetch("http://localhost/health", { client });
                                                         if (res.ok && (await res.text()) === "ok") return;
                                                       } catch {}
                                                       await new Promise((resolve) => setTimeout(resolve, 100));
                                                     }
                                                     throw new Error("control channel health never became available");
                                                   }

                                                   await waitForHealth();

                                                   const ws = new WebSocket("ws://localhost/ws", { client });
                                                   const waiters = new Map();
                                                   ws.onmessage = (event) => {
                                                     const message = JSON.parse(String(event.data));
                                                     const waiter = waiters.get(message.type);
                                                     if (waiter !== undefined) {
                                                       waiters.delete(message.type);
                                                       waiter(message);
                                                     }
                                                   };
                                                   function waitFor(type) {
                                                     return new Promise((resolve, reject) => {
                                                       const timer = setTimeout(() => reject(new Error(`timed out waiting for ${type}`)), 5000);
                                                       waiters.set(type, (message) => { clearTimeout(timer); resolve(message); });
                                                     });
                                                   }
                                                   await new Promise((resolve, reject) => {
                                                     ws.onopen = () => resolve(undefined);
                                                     ws.onerror = () => reject(new Error("websocket failed to open"));
                                                   });
                                                   ws.send(JSON.stringify({
                                                     version: 1,
                                                     type: "control.hello",
                                                     payload: { sessionId: "test-session" },
                                                   }));
                                                   await waitFor("control.ready");
                                                   ws.send(JSON.stringify({ version: 1, type: "control.ping", correlationId: "p1" }));
                                                   await waitFor("control.pong");
                                                   ws.close();
                                                   client.close();
                                                   console.log("deno control channel ok");
                                                   """;

    [Fact(Timeout = 30_000)]
    public async Task HealthEndpointRespondsOverUnixSocket()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var (application, host) = await ReplControlTestHost.StartAsync(registry, timeout.Token);
        await using (application)
        {
            var response = await SendHttpRequestAsync(host.SocketPath, "GET /health", timeout.Token);
            Assert.StartsWith("HTTP/1.1 200", response);
            Assert.Contains("ok", response);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task BusHandshakeBindsSessionAndPings()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var (application, host) = await ReplControlTestHost.StartAsync(registry, timeout.Token);
        await using (application)
        {
            using var socket = await ConnectWebSocketAsync(host.SocketPath, timeout.Token);
            await SendBusAsync(
                socket,
                """{"version":1,"type":"control.hello","payload":{"sessionId":"test-session"}}""",
                timeout.Token);
            var ready = await ReceiveBusAsync(socket, timeout.Token);
            Assert.Contains("\"type\":\"control.ready\"", ready);

            await SendBusAsync(
                socket,
                """{"version":1,"type":"control.ping","correlationId":"p1"}""",
                timeout.Token);
            var pong = await ReceiveBusAsync(socket, timeout.Token);
            Assert.Contains("\"type\":\"control.pong\"", pong);
            Assert.Contains("\"correlationId\":\"p1\"", pong);
        }
    }

    [Theory(Timeout = 30_000)]
    [InlineData("session\r\nFORGED\u001b[2J\u2028tail\\n", "ping", "session\\r\\nFORGED\\u001b[2J\\u2028tail\\\\n", "ping")]
    [InlineData("session", "ping\r\nFORGED\u001b[2J\u2028tail\\n", "session", "ping\\r\\nFORGED\\u001b[2J\\u2028tail\\\\n")]
    [InlineData("session", null, "session", "(null)")]
    public async Task BusLogsEscapePeerFieldsAndPreservePongCorrelation(
        string sessionId, string? correlationId, string loggedSessionId, string loggedCorrelationId)
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness authenticates this request over a Unix domain socket.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        using var area = TempArea.Create("control-logging-tests");
        using var logs = new FileLoggerProvider(area.Path);
        // The provider is closed below to flush the file before it is read; the factory is
        // never used again after the host stops.
        // ReSharper disable once AccessToDisposedClosure
        using var factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, sessionId);
        using var host = new ReplControlHost(
            TestApplicationPaths.CreateControlSocketPath(), registry, factory.CreateLogger<ReplControlHost>());
        await using (var application = await ReplControlTestHost.StartAsync(host.SocketPath, host, deadline.Token))
        {
            using var socket = await ConnectWebSocketAsync(host.SocketPath, deadline.Token);
            var hello = new ReplEnvelope(
                1, ReplMessageType.ControlHello,
                Payload: JsonSerializer.SerializeToElement(new { sessionId }));
            await SendBusAsync(socket, JsonSerializer.Serialize(hello, ReplControlJsonContext.Default.ReplEnvelope), deadline.Token);
            Assert.Contains("\"type\":\"control.ready\"", await ReceiveBusAsync(socket, deadline.Token));

            var ping = new ReplEnvelope(1, ReplMessageType.ControlPing, correlationId);
            // JSON permits framing whitespace; those physical newlines also need log encoding.
            await SendBusAsync(
                socket, "\r\n" + JsonSerializer.Serialize(ping, ReplControlJsonContext.Default.ReplEnvelope) + "\r\n",
                deadline.Token);
            using var pong = JsonDocument.Parse(await ReceiveBusAsync(socket, deadline.Token));
            Assert.Equal(ReplMessageType.ControlPong, pong.RootElement.GetProperty("type").GetString());
            Assert.Equal(correlationId, pong.RootElement.GetProperty("correlationId").GetString());

            await SendAllAsync(socket, BuildClientFrame([], 0x8), deadline.Token);
            var (opcode, _) = await ReceiveFrameAsync(socket, deadline.Token);
            Assert.Equal(0x8, opcode);
            // Joining the host pins the receive-loop terminal log before inspecting the file.
            await application.StopAsync(deadline.Token);
        }

        // ReSharper disable once DisposeOnUsingVariable
        logs.Dispose();
        // Assert the FileLoggerProvider contract: record header and message share one physical line.
        var lines = File.ReadAllLines(Path.Combine(area.Path, $"maieutics-{Environment.ProcessId}.log"));
        var identity = Assert.Single(lines, line => line.Contains("Control identity ", StringComparison.Ordinal));
        Assert.Contains($"Control identity {loggedSessionId} peer ", identity);
        var accepted = Assert.Single(lines, line => line.Contains("Control-bus connection accepted", StringComparison.Ordinal));
        Assert.Contains($"accepted for session {loggedSessionId} (peer process ", accepted);
        var pingLog = Assert.Single(lines, line => line.Contains("Control ping ", StringComparison.Ordinal));
        Assert.EndsWith($"Control ping {loggedCorrelationId}.", pingLog);
        var message = Assert.Single(lines, line => line.Contains("Control message received: ", StringComparison.Ordinal));
        Assert.Contains("Control message received: \\r\\n{", message);
        Assert.EndsWith("\\r\\n.", message);
        var ended = Assert.Single(lines, line => line.Contains("ended gracefully.", StringComparison.Ordinal));
        Assert.EndsWith($"Control-bus receive loop for session {loggedSessionId} ended gracefully.", ended);
        Assert.DoesNotContain(lines, line => line.StartsWith("FORGED", StringComparison.Ordinal));
        foreach (var line in lines)
        {
            Assert.DoesNotContain('\u001b', line);
            Assert.DoesNotContain('\u2028', line);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task BusValidatesCommOrderingAndRejectsUnknownTypes()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var (application, host) = await ReplControlTestHost.StartAsync(registry, timeout.Token);
        await using (application)
        {
            using var socket = await ConnectWebSocketAsync(host.SocketPath, timeout.Token);
            await SendBusAsync(
                socket,
                """{"version":1,"type":"control.hello","payload":{"sessionId":"test-session"}}""",
                timeout.Token);
            await ReceiveBusAsync(socket, timeout.Token);

            await SendBusAsync(
                socket,
                """{"version":1,"type":"comm.msg","payload":{"commId":"c1"}}""",
                timeout.Token);
            Assert.Contains("comm_not_open", await ReceiveBusAsync(socket, timeout.Token));

            await SendBusAsync(
                socket,
                """{"version":1,"type":"comm.open","payload":{"commId":"c1","targetName":"test"}}""",
                timeout.Token);
            Assert.Contains("\"type\":\"comm.ack\"", await ReceiveBusAsync(socket, timeout.Token));

            await SendBusAsync(
                socket,
                """{"version":1,"type":"comm.msg","payload":{"commId":"c1"}}""",
                timeout.Token);
            Assert.Contains("\"type\":\"comm.ack\"", await ReceiveBusAsync(socket, timeout.Token));

            await SendBusAsync(
                socket,
                """{"version":1,"type":"nonsense.unknown"}""",
                timeout.Token);
            Assert.Contains("unknown_message", await ReceiveBusAsync(socket, timeout.Token));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task FragmentedWebSocketMessageAtLimitIsAccepted()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var (application, host) = await ReplControlTestHost.StartAsync(registry, timeout.Token);
        await using (application)
        {
            using var socket = await ConnectWebSocketAsync(host.SocketPath, timeout.Token);
            await SendBusAsync(
                socket,
                """{"version":1,"type":"control.hello","payload":{"sessionId":"test-session"}}""",
                timeout.Token);
            await ReceiveBusAsync(socket, timeout.Token);

            var message = CreateBusMessageOfSize(ReplControlLimits.MaximumInboundMessageBytes);
            await SendFragmentedBusAsync(socket, message, timeout.Token);

            var pong = await ReceiveBusAsync(socket, timeout.Token);
            Assert.Contains("\"type\":\"control.pong\"", pong);
            Assert.Contains("\"correlationId\":\"limit\"", pong);
        }
    }

    [Theory(Timeout = 30_000)]
    [InlineData(1)]
    [InlineData(1024 * 1024)]
    public async Task OversizedFragmentedWebSocketMessageClosesWithoutDispatch(int bytesOverLimit)
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var (application, host) = await ReplControlTestHost.StartAsync(registry, timeout.Token);
        await using (application)
        {
            using var socket = await ConnectWebSocketAsync(host.SocketPath, timeout.Token);
            await SendBusAsync(
                socket,
                """{"version":1,"type":"control.hello","payload":{"sessionId":"test-session"}}""",
                timeout.Token);
            await ReceiveBusAsync(socket, timeout.Token);

            var message = CreateBusMessageOfSize(
                ReplControlLimits.MaximumInboundMessageBytes + bytesOverLimit);
            await SendFragmentedBusAsync(socket, message, timeout.Token, true);

            var (opcode, payload) = await ReceiveFrameAsync(socket, timeout.Token);
            Assert.Equal(0x8, opcode);
            Assert.Equal((ushort)WebSocketCloseStatus.MessageTooBig, BinaryPrimitives.ReadUInt16BigEndian(payload));
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ControlCancelCancelsInFlightToolCall()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (application, host) = await ReplControlTestHost.StartAsync(
            registry,
            timeout.Token,
            [CreateBlockingFunction(started)]);
        await using (application)
        {
            using var socket = await ConnectWebSocketAsync(host.SocketPath, timeout.Token);
            await SendBusAsync(
                socket,
                """{"version":1,"type":"control.hello","payload":{"sessionId":"test-session"}}""",
                timeout.Token);
            await ReceiveBusAsync(socket, timeout.Token);

            var token = timeout.Token;

            var invoke = Task.Run(
                () => PostToolInvokeAsync(
                    host.SocketPath,
                    "blocking_test",
                    "{}",
                    "cancel-me",
                    token),
                timeout.Token);
            await started.Task.WaitAsync(timeout.Token);
            await SendBusAsync(
                socket,
                """{"version":1,"type":"control.cancel","payload":{"correlationId":"cancel-me"}}""",
                timeout.Token);
            Assert.Contains("control.cancelled", await ReceiveBusAsync(socket, timeout.Token));

            var response = await invoke;
            Assert.Contains("\"status\":\"cancelled\"", response);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ToolProgressIsPushedOverTheBus()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var (application, host) = await ReplControlTestHost.StartAsync(
            registry,
            timeout.Token,
            [CreateProgressFunction()]);
        await using (application)
        {
            using var socket = await ConnectWebSocketAsync(host.SocketPath, timeout.Token);
            await SendBusAsync(
                socket,
                """{"version":1,"type":"control.hello","payload":{"sessionId":"test-session"}}""",
                timeout.Token);
            await ReceiveBusAsync(socket, timeout.Token);

            var token = timeout.Token;

            var invoke = Task.Run(
                () => PostToolInvokeAsync(
                    host.SocketPath,
                    "progress_test",
                    "{}",
                    "progress-1",
                    token),
                timeout.Token);
            var progress = await ReceiveBusAsync(socket, timeout.Token);
            Assert.Contains("\"type\":\"tool.progress\"", progress);
            Assert.Contains("\"correlationId\":\"progress-1\"", progress);
            Assert.Contains("\"stage\":\"building\"", progress);

            var response = await invoke;
            Assert.Contains("\"status\":\"ok\"", response);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task LinuxRejectsPeerNotInRegistry()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Skip("Peer-process identity (SO_PEERCRED) is only resolvable on Linux.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId + 1_000_000, "other-session");
        var (application, host) = await ReplControlTestHost.StartAsync(registry, timeout.Token);
        await using (application)
        {
            var response = await SendHttpRequestAsync(host.SocketPath, "GET /health", timeout.Token);
            Assert.Contains("403", response);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task LinuxRegistryRebindChangesAcceptedPeer()
    {
        if (!OperatingSystem.IsLinux())
            Assert.Skip("Peer-process identity (SO_PEERCRED) is only resolvable on Linux.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var (application, host) = await ReplControlTestHost.StartAsync(registry, timeout.Token);
        await using (application)
        {
            var accepted = await SendHttpRequestAsync(host.SocketPath, "GET /health", timeout.Token);
            Assert.Contains("200", accepted);

            registry.Unregister(Environment.ProcessId);
            registry.Register(Environment.ProcessId + 1_000_000, "other-session");
            var rejected = await SendHttpRequestAsync(host.SocketPath, "GET /health", timeout.Token);
            Assert.Contains("403", rejected);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task BusToolInvokeBindsTheOwnerAgentSessionForSessionScopedGates()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var ownerSessionId = Agent.AgentSessionId.Create().Value.ToString("N");
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "repl-default");
        registry.RegisterOwner(Environment.ProcessId, ownerSessionId);

        string? captured = null;
        var probe = AIFunctionFactory.Create(
            (AIFunctionArguments arguments) =>
            {
                captured = Agent.ScriptInvocationContext.TryGet(arguments)?.SessionId;
                return JsonSerializer.SerializeToElement(new { ok = true });
            },
            new AIFunctionFactoryOptions { Name = "probe_session", Description = "Captures the bound session." });

        var (application, host) = await ReplControlTestHost.StartAsync(registry, timeout.Token, [probe]);
        await using (application)
        {
            using var socket = await ConnectWebSocketAsync(host.SocketPath, timeout.Token);
            await SendBusAsync(
                socket,
                """{"version":1,"type":"control.hello","payload":{"sessionId":"repl-default"}}""",
                timeout.Token);
            var ready = await ReceiveBusAsync(socket, timeout.Token);
            Assert.Contains("\"type\":\"control.ready\"", ready);

            await SendBusAsync(
                socket,
                """{"version":1,"type":"tool.invoke","correlationId":"t1","payload":{"tool":"probe_session","arguments":{}}}""",
                timeout.Token);
            var result = await ReceiveBusAsync(socket, timeout.Token);
            Assert.Contains("\"status\":\"ok\"", result);
            Assert.Equal(ownerSessionId, captured);
        }
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ApplicationStopDrainsControlSocketsBeforeTheClientCloses(bool helloCompleted)
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control-host socket harness is Unix-only.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "stopping-session");
        var (application, host) = await ReplControlTestHost.StartAsync(registry, deadline.Token);
        using var controlOwner = host;
        await using var applicationOwner = application;
        // Disposed in the finally block so the server sees the close before cleanup waits.
        var socket = await ConnectWebSocketAsync(host.SocketPath, deadline.Token);
        Task? stop = null;
        try
        {
            if (helloCompleted)
            {
                await SendBusAsync(socket,
                    """{"version":1,"type":"control.hello","payload":{"sessionId":"stopping-session"}}""",
                    deadline.Token);
                Assert.Contains("control.ready", await ReceiveBusAsync(socket, deadline.Token));
            }
            // Keep the peer open: only ApplicationStopping can release the pending
            // hello/read. The server must not depend on client disposal to stop.
            stop = application.StopAsync(CancellationToken.None);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            wait.CancelAfter(TimeSpan.FromSeconds(5));
            await stop.WaitAsync(wait.Token);
        }
        finally
        {
            socket.Dispose();
            if (stop is not null)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await stop.WaitAsync(cleanup.Token);
            }
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task DisposeRemovesSocketFile()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var (application, host) = await ReplControlTestHost.StartAsync(
            new ReplControlSessionRegistry(),
            timeout.Token);
        var socketPath = host.SocketPath;
        Assert.True(File.Exists(socketPath));

        await application.StopAsync(timeout.Token);
        await application.DisposeAsync();
        Assert.False(File.Exists(socketPath));
    }

    [Fact(Timeout = 30_000)]
    public async Task ToolInvokeEndpointRunsWorkspaceFunctions()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var root = Path.Combine(Path.GetTempPath(), $"mc-tools-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var functions = new WorkspaceFunctions(SessionWorkspaceRouter.Fixed(Workspace.Create(root, root))).Functions;
            var registry = new ReplControlSessionRegistry();
            registry.Register(Environment.ProcessId, "test-session");
            var (application, host) = await ReplControlTestHost.StartAsync(
                registry,
                timeout.Token,
                functions);
            await using (application)
            {
                var success = await PostToolInvokeAsync(
                    host.SocketPath,
                    "list_directory",
                    "{}",
                    null,
                    timeout.Token);
                Assert.Contains("\"status\":\"ok\"", success);
                Assert.Contains("\"uri\"", success);

                var missing = await PostToolInvokeAsync(
                    host.SocketPath,
                    "repl_execute",
                    "{}",
                    null,
                    timeout.Token);
                Assert.Contains("tool_not_found", missing);

                using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(host.SocketPath), timeout.Token);
                await SendAllAsync(
                    socket,
                    "GET /v1/tools HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n"u8.ToArray(),
                    timeout.Token);
                var rawResponse = await ReadUntilEndAsync(socket, timeout.Token);
                var bodyStart = rawResponse.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                Assert.True(bodyStart > 0);
                using var document = JsonDocument.Parse(rawResponse[(bodyStart + 4)..]);
                var tools = document.RootElement.GetProperty("tools").EnumerateArray().ToArray();
                Assert.Contains(tools, static tool =>
                    tool.GetProperty("name").GetString() == "list_directory" &&
                    tool.GetProperty("inputSchema").GetProperty("type").GetString() == "object");
            }
        }
        finally
        {
            await TempArea.DeleteAsync(root, CancellationToken.None);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ToolInvokeAcceptsBodyAtLimitAndRejectsOneByteOver()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var invocations = 0;
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var (application, host) = await ReplControlTestHost.StartAsync(
            registry,
            timeout.Token,
            [CreatePayloadFunction(() => invocations++)]);
        await using (application)
        {
            var accepted = await PostRawToolInvokeAsync(
                host.SocketPath,
                CreateToolInvokeBodyOfSize(ReplControlLimits.MaximumInboundMessageBytes),
                false,
                timeout.Token);
            Assert.StartsWith("HTTP/1.1 200", accepted);
            Assert.Contains("\"status\":\"ok\"", accepted);
            Assert.Equal(1, invocations);

            var rejected = await PostRawToolInvokeAsync(
                host.SocketPath,
                CreateToolInvokeBodyOfSize(ReplControlLimits.MaximumInboundMessageBytes + 1),
                false,
                timeout.Token);
            Assert.StartsWith("HTTP/1.1 413", rejected);
            Assert.Equal(1, invocations);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task ChunkedToolInvokeOverLimitIsRejectedBeforeInvocation()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var invocations = 0;
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var (application, host) = await ReplControlTestHost.StartAsync(
            registry,
            timeout.Token,
            [CreatePayloadFunction(() => invocations++)]);
        await using (application)
        {
            var rejected = await PostRawToolInvokeAsync(
                host.SocketPath,
                CreateToolInvokeBodyOfSize(ReplControlLimits.MaximumInboundMessageBytes + 1),
                true,
                timeout.Token);

            Assert.StartsWith("HTTP/1.1 413", rejected);
            Assert.Equal(0, invocations);
        }
    }

    [Theory]
    [InlineData("HTTP/1.1 413 Payload Too Large\r\nContent-Length: 0\r\n\r\n", true)]
    [InlineData("HTTP/1.1 413 Payload Too Large\r\nContent-Length: 3\r\n\r\nerr", true)]
    [InlineData("HTTP/1.1 413 Payload Too Large\r\nContent-Length: 3\r\n\r\ner", false)]
    [InlineData("HTTP/1.1 413 Payload Too Large\r\nTransfer-Encoding: chunked\r\n\r\n3\r\nerr\r\n0\r\n\r\n", true)]
    [InlineData("HTTP/1.1 413 Payload Too Large\r\nTransfer-Encoding: chunked\r\n\r\n3\r\ner", false)]
    [InlineData("HTTP/1.1 413 Payload Too Large\r\nConnection: close\r\n\r\n", false)]
    public void PayloadTooLargeResetRequiresCompleteResponseFraming(string response, bool expected)
    {
        Assert.Equal(expected, IsCompletePayloadTooLargeResponse(new StringBuilder(response)));
    }

    [Fact(Timeout = 30_000)]
    public async Task ToolInvokeRejectsJsonBeyondTheDepthLimit()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var invocations = 0;
        var registry = new ReplControlSessionRegistry();
        registry.Register(Environment.ProcessId, "test-session");
        var (application, host) = await ReplControlTestHost.StartAsync(
            registry,
            timeout.Token,
            [CreatePayloadFunction(() => invocations++)]);
        await using (application)
        {
            var nested = new string('[', ReplControlLimits.MaximumJsonDepth) +
                         "0" +
                         new string(']', ReplControlLimits.MaximumJsonDepth);
            var body =
                "{\"version\":1,\"tool\":\"payload_test\",\"arguments\":{\"value\":" + nested +
                "},\"sessionId\":\"test-session\"}";
            var rejected = await PostRawToolInvokeAsync(host.SocketPath, body, false, timeout.Token);

            Assert.StartsWith("HTTP/1.1 400", rejected);
            Assert.Equal(0, invocations);
        }
    }

    [Fact(Timeout = 90_000)]
    public async Task RealDenoClientTalksToControlChannelOverUnixSocket()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The control host test harness and its real Deno client ride a Unix domain socket.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var registry = new ReplControlSessionRegistry();
        var (application, host) = await ReplControlTestHost.StartAsync(registry, timeout.Token);
        await using (application)
        {
            var scriptPath = Path.Combine(
                Path.GetTempPath(),
                $"maieutics-control-deno-{Guid.NewGuid():N}.ts");
            await File.WriteAllTextAsync(scriptPath, DenoControlClientScript, timeout.Token);
            try
            {
                var startInfo = new ProcessStartInfo("deno")
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false
                };
                startInfo.ArgumentList.Add("run");
                startInfo.ArgumentList.Add("--no-prompt");
                startInfo.ArgumentList.Add("--allow-net");
                startInfo.ArgumentList.Add("--allow-read");
                startInfo.ArgumentList.Add("--allow-write");
                startInfo.ArgumentList.Add(scriptPath);
                startInfo.ArgumentList.Add(host.SocketPath);
                await using var child = await TestChildProcess.StartAsync(startInfo, timeout.Token);
                registry.Register(child.Id, "test-session");

                // The client exits on its own; disposal still kills a hung tree, so the child
                // never outlives the test. Pipes are drained concurrently by the child wrapper.
                _ = await child.ReadToEndAsync(timeout.Token);
                Assert.Equal(0, child.Raw.ExitCode);
            }
            finally
            {
                File.Delete(scriptPath);
            }
        }
    }

    private static async Task<string> SendHttpRequestAsync(string socketPath, string requestLine, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
        var request = $"{requestLine} HTTP/1.1\r\nHost: localhost\r\nConnection: close\r\n\r\n";
        await socket.SendAsync(Encoding.ASCII.GetBytes(request), SocketFlags.None, ct);
        return await ReadUntilEndAsync(socket, ct);
    }

    private static async Task<string> PostToolInvokeAsync(
        string socketPath,
        string tool,
        string argumentsJson,
        string? correlationId,
        CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
        var correlation = string.IsNullOrWhiteSpace(correlationId)
            ? string.Empty
            : ",\"correlationId\":\"" + correlationId + "\"";
        var body =
            "{\"version\":1,\"tool\":\"" + tool + "\",\"arguments\":" + argumentsJson +
            correlation + ",\"sessionId\":\"test-session\"}";
        var request =
            "POST /v1/tool.invoke HTTP/1.1\r\n" +
            "Host: localhost\r\n" +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n" +
            "Connection: close\r\n\r\n" +
            body;
        await socket.SendAsync(Encoding.UTF8.GetBytes(request), SocketFlags.None, ct);
        return await ReadUntilEndAsync(socket, ct);
    }

    private static async Task<string> PostRawToolInvokeAsync(
        string socketPath,
        string body,
        bool chunked,
        CancellationToken cancellationToken)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var headers = chunked
            ? "POST /v1/tool.invoke HTTP/1.1\r\n" +
              "Host: localhost\r\n" +
              "Content-Type: application/json\r\n" +
              "Transfer-Encoding: chunked\r\n" +
              "Connection: close\r\n\r\n" +
              $"{bodyBytes.Length:X}\r\n"
            : "POST /v1/tool.invoke HTTP/1.1\r\n" +
              "Host: localhost\r\n" +
              "Content-Type: application/json\r\n" +
              $"Content-Length: {bodyBytes.Length}\r\n" +
              "Connection: close\r\n\r\n";
        // Read concurrently with the send so an early rejection is captured before Kestrel aborts
        // the unread request body and resets the connection.
        var response = ReadUntilEndAsync(socket, cancellationToken, true);
        try
        {
            await SendAllAsync(socket, Encoding.ASCII.GetBytes(headers), cancellationToken);
            await SendAllAsync(socket, bodyBytes, cancellationToken);
            if (chunked) await SendAllAsync(socket, "\r\n0\r\n\r\n"u8.ToArray(), cancellationToken);
        }
        catch (SocketException)
        {
            // The server may finish an early 413 response before the client has flushed the rejected body.
        }

        return await response;
    }

    private static async Task<Socket> ConnectWebSocketAsync(string socketPath, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
        var handshake =
            "GET /ws HTTP/1.1\r\n" +
            "Host: localhost\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n";
        await socket.SendAsync(Encoding.ASCII.GetBytes(handshake), SocketFlags.None, ct);
        var response = await ReadUntilHeadersAsync(socket, ct);
        Assert.Contains("101", response);
        return socket;
    }

    private static async Task SendBusAsync(Socket socket, string json, CancellationToken ct)
    {
        await SendAllAsync(socket, BuildClientFrame(Encoding.UTF8.GetBytes(json), 0x1), ct);
    }

    private static async Task SendFragmentedBusAsync(
        Socket socket,
        string json,
        CancellationToken cancellationToken,
        bool allowEarlyClose = false)
    {
        var payload = Encoding.UTF8.GetBytes(json);
        var firstLength = payload.Length / 2;
        await SendAllAsync(
            socket,
            BuildClientFrame(payload.AsSpan(0, firstLength), 0x1, false),
            cancellationToken);
        try
        {
            await SendAllAsync(
                socket,
                BuildClientFrame(payload.AsSpan(firstLength), 0x0),
                cancellationToken);
        }
        catch (SocketException) when (allowEarlyClose)
        {
            // A well-over-limit message can be rejected before its final frame has fully flushed.
        }
    }

    private static async Task<string> ReceiveBusAsync(Socket socket, CancellationToken ct)
    {
        var (opcode, payload) = await ReceiveFrameAsync(socket, ct);
        Assert.Equal(0x1, opcode);
        return Encoding.UTF8.GetString(payload);
    }

    private static AIFunction CreateBlockingFunction(TaskCompletionSource? started = null)
    {
        return AIFunctionFactory.Create(
            (CancellationToken ct) => WaitForCancellationAsync(ct, started),
            new AIFunctionFactoryOptions
            {
                Name = "blocking_test",
                Description = "Blocks until cancelled."
            });
    }

    private static AIFunction CreateProgressFunction()
    {
        return AIFunctionFactory.Create(
            ReportProgressAsync,
            new AIFunctionFactoryOptions
            {
                Name = "progress_test",
                Description = "Reports progress then returns."
            });
    }

    private static AIFunction CreatePayloadFunction(Action invoked)
    {
        return AIFunctionFactory.Create(
            (string value) =>
            {
                invoked();
                return JsonSerializer.SerializeToElement(new { length = value.Length });
            },
            new AIFunctionFactoryOptions
            {
                Name = "payload_test",
                Description = "Returns the input length."
            });
    }

    private static async Task<object?> ReportProgressAsync(
        AIFunctionArguments arguments,
        CancellationToken ct)
    {
        if (arguments.Context is { } map &&
            map.TryGetValue(typeof(ReplToolProgress), out var raw) &&
            raw is ReplToolProgress progress)
            await progress.ReportAsync(
                new ToolProgressPayload(50, 100, "building"),
                ct);

        return JsonSerializer.SerializeToElement(new { done = true });
    }

    private static async Task<object?> WaitForCancellationAsync(CancellationToken ct, TaskCompletionSource? started = null)
    {
        started?.TrySetResult();
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var registration = ct.Register(() => completion.TrySetResult());
        await completion.Task.WaitAsync(ct);
        return JsonSerializer.SerializeToElement(new { cancelled = true });
    }

    private static async Task<string> ReadUntilEndAsync(
        Socket socket,
        CancellationToken ct,
        bool acceptResetAfterPayloadTooLarge = false)
    {
        var builder = new StringBuilder();
        var buffer = new byte[4096];
        while (true)
        {
            int read;
            try
            {
                read = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct);
            }
            catch (SocketException exception) when
                (acceptResetAfterPayloadTooLarge &&
                 exception.SocketErrorCode == SocketError.ConnectionReset &&
                 IsCompletePayloadTooLargeResponse(builder))
            {
                return builder.ToString();
            }

            if (read == 0) return builder.ToString();

            builder.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
    }

    private static bool IsCompletePayloadTooLargeResponse(StringBuilder builder)
    {
        var response = builder.ToString();
        var headerEnd = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (headerEnd < 0) return false;

        var headerLines = response[..headerEnd].Split("\r\n");
        if (headerLines.Length == 0 ||
            !headerLines[0].StartsWith("HTTP/1.1 413 ", StringComparison.Ordinal))
            return false;

        int? contentLength = null;
        var chunked = false;
        foreach (var line in headerLines.AsSpan(1))
        {
            var separator = line.IndexOf(':');
            if (separator <= 0) return false;

            var name = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                chunked |= value
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Any(static token => token.Equals("chunked", StringComparison.OrdinalIgnoreCase));
            }
            else if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedLength) ||
                    parsedLength < 0 ||
                    contentLength is { } existingLength && existingLength != parsedLength)
                    return false;

                contentLength = parsedLength;
            }
        }

        var bodyStart = headerEnd + 4;
        if (chunked) return HasCompleteChunkedBody(response.AsSpan(bodyStart));
        return contentLength is { } bodyLength && response.Length - bodyStart >= bodyLength;
    }

    private static bool HasCompleteChunkedBody(ReadOnlySpan<char> body)
    {
        var offset = 0;
        while (true)
        {
            var sizeLineEndOffset = body[offset..].IndexOf("\r\n", StringComparison.Ordinal);
            if (sizeLineEndOffset < 0) return false;

            var sizeText = body.Slice(offset, sizeLineEndOffset);
            var extensionSeparator = sizeText.IndexOf(';');
            if (extensionSeparator >= 0) sizeText = sizeText[..extensionSeparator];
            if (!int.TryParse(
                    sizeText.Trim(),
                    NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture,
                    out var chunkSize) ||
                chunkSize < 0)
                return false;

            offset += sizeLineEndOffset + 2;
            if (chunkSize == 0)
            {
                while (true)
                {
                    var trailerLineEndOffset = body[offset..].IndexOf("\r\n", StringComparison.Ordinal);
                    if (trailerLineEndOffset < 0) return false;
                    if (trailerLineEndOffset == 0) return true;

                    offset += trailerLineEndOffset + 2;
                }
            }

            if (chunkSize > body.Length - offset) return false;

            var chunkEnd = offset + chunkSize;
            if (body.Length - chunkEnd < 2 ||
                body.Slice(chunkEnd, 2) is not "\r\n")
                return false;

            offset = chunkEnd + 2;
        }
    }

    private static async Task<string> ReadUntilHeadersAsync(Socket socket, CancellationToken ct)
    {
        var builder = new StringBuilder();
        var buffer = new byte[4096];
        while (!builder.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
        {
            var read = await socket.ReceiveAsync(buffer.AsMemory(), SocketFlags.None, ct);
            if (read == 0) return builder.ToString();

            builder.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }

        return builder.ToString();
    }

    private static string CreateBusMessageOfSize(int size)
    {
        const string prefix = "{\"version\":1,\"type\":\"control.ping\",\"correlationId\":\"limit\",\"padding\":\"";
        const string suffix = "\"}";
        var paddingLength = size - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(suffix);
        if (paddingLength < 0) throw new ArgumentOutOfRangeException(nameof(size));

        return prefix + new string('x', paddingLength) + suffix;
    }

    private static string CreateToolInvokeBodyOfSize(int size)
    {
        const string prefix = "{\"version\":1,\"tool\":\"payload_test\",\"arguments\":{\"value\":\"";
        const string suffix = "\"},\"sessionId\":\"test-session\"}";
        var valueLength = size - Encoding.UTF8.GetByteCount(prefix) - Encoding.UTF8.GetByteCount(suffix);
        if (valueLength < 0) throw new ArgumentOutOfRangeException(nameof(size));

        return prefix + new string('x', valueLength) + suffix;
    }

    private static byte[] BuildClientFrame(ReadOnlySpan<byte> payload, int opcode, bool endOfMessage = true)
    {
        var mask = new byte[4];
        Random.Shared.NextBytes(mask);
        using var stream = new MemoryStream();
        stream.WriteByte((byte)((endOfMessage ? 0x80 : 0) | opcode));
        if (payload.Length < 126)
        {
            stream.WriteByte((byte)(0x80 | payload.Length));
        }
        else if (payload.Length <= ushort.MaxValue)
        {
            stream.WriteByte(0x80 | 126);
            Span<byte> length = stackalloc byte[sizeof(ushort)];
            BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)payload.Length);
            stream.Write(length);
        }
        else
        {
            stream.WriteByte(0x80 | 127);
            Span<byte> length = stackalloc byte[sizeof(ulong)];
            BinaryPrimitives.WriteUInt64BigEndian(length, (ulong)payload.Length);
            stream.Write(length);
        }

        stream.Write(mask);
        for (var i = 0; i < payload.Length; i++) stream.WriteByte((byte)(payload[i] ^ mask[i % 4]));

        return stream.ToArray();
    }

    private static async Task SendAllAsync(
        Socket socket,
        ReadOnlyMemory<byte> bytes,
        CancellationToken cancellationToken)
    {
        while (!bytes.IsEmpty)
        {
            var sent = await socket.SendAsync(bytes, SocketFlags.None, cancellationToken);
            if (sent == 0) throw new EndOfStreamException("The control channel closed while receiving a test request.");

            bytes = bytes[sent..];
        }
    }

    private static async Task<(int Opcode, byte[] Payload)> ReceiveFrameAsync(Socket socket, CancellationToken ct)
    {
        var header = await ReadExactAsync(socket, 2, ct);
        var opcode = header[0] & 0x0F;
        var length = header[1] & 0x7F;
        if (length == 126)
        {
            var extended = await ReadExactAsync(socket, 2, ct);
            length = (extended[0] << 8) | extended[1];
        }
        else if (length == 127)
        {
            throw new NotSupportedException("The echo server must not send extended 64-bit frame lengths.");
        }

        return (opcode, await ReadExactAsync(socket, length, ct));
    }

    private static async Task<byte[]> ReadExactAsync(Socket socket, int count, CancellationToken ct)
    {
        var result = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var read = await socket.ReceiveAsync(result.AsMemory(offset, count - offset), SocketFlags.None, ct);
            if (read == 0) throw new EndOfStreamException("The control channel closed the connection.");

            offset += read;
        }

        return result;
    }
}

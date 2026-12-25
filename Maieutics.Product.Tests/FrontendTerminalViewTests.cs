using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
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

/// <summary>The session-owned terminal view surface: listing, the half-duplex screen
/// socket, viewer input, and interrupt over the real registry and a fake PTY.</summary>
[Collection(ProductIntegrationCollection.Name)]
public sealed class FrontendTerminalViewTests
{
    [Fact(Timeout = 30_000)]
    public async Task StreamPublishesSnapshotsAndLaterFramesForTheAddressedSession()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TerminalViewFixture.StartAsync(token);
        var owner = fixture.Manager.Id;
        var run = await fixture.StartPersistentAsync(owner, token);
        var terminalId = run.SessionId;

        using var socket = await fixture.ConnectAsync(owner, terminalId, token);
        var first = await ReceiveAsync(socket, token);
        Assert.Equal("terminal.snapshot", first.GetProperty("type").GetString());
        Assert.Equal(terminalId, first.GetProperty("sessionId").GetString());
        Assert.Equal("idle", first.GetProperty("state").GetString());

        fixture.Process.Emit("hello from the agent");
        var frame = await fixture.ReceiveUntilAsync(
            socket,
            body => body.GetProperty("lines").EnumerateArray()
                .Any(row => row.GetProperty("text").GetString()?.Contains("hello from the agent") == true),
            token);
        Assert.Equal("terminal.frame", frame.GetProperty("type").GetString());
        Assert.Equal("hello from the agent", frame.GetProperty("lines").EnumerateArray()
            .Select(row => row.GetProperty("text").GetString())
            .First(text => text?.Contains("hello from the agent") == true));

        using var input = await fixture.PostInputAsync(owner, terminalId, "echo hi\n", token);
        Assert.Equal(HttpStatusCode.OK, input.StatusCode);
        Assert.Contains(fixture.Process.HexWrites, hex => hex.Contains(
            Convert.ToHexString(Encoding.UTF8.GetBytes("echo hi\n")), StringComparison.Ordinal));

        using var interrupt = await fixture.PostInterruptAsync(owner, terminalId, token);
        Assert.Equal(HttpStatusCode.OK, interrupt.StatusCode);
        Assert.Contains(fixture.Process.HexWrites, hex => hex.Contains("03", StringComparison.Ordinal));
    }

    [Fact(Timeout = 30_000)]
    public async Task TerminalRoutesAreScopedToTheAddressedSession()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TerminalViewFixture.StartAsync(token);
        var owner = fixture.Manager.Id;
        var other = fixture.Manager.StartNew();
        var run = await fixture.StartPersistentAsync(owner, token);

        using var list = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{owner.Value:N}/terminals", token);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var body = await list.Content.ReadFromJsonAsync<JsonElement>(token);
        var entry = Assert.Single(body.GetProperty("terminals").EnumerateArray());
        Assert.Equal(run.SessionId, entry.GetProperty("sessionId").GetString());

        using var otherList = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{other.Value:N}/terminals", token);
        Assert.Equal(HttpStatusCode.OK, otherList.StatusCode);
        Assert.Empty((await otherList.Content.ReadFromJsonAsync<JsonElement>(token))
            .GetProperty("terminals").EnumerateArray());

        using var foreignInput = await fixture.PostInputAsync(other, run.SessionId, "x", token);
        Assert.Equal(HttpStatusCode.NotFound, foreignInput.StatusCode);
        Assert.Equal("terminal_session_not_found", await ErrorCodeAsync(foreignInput, token));

        using var unknownSession = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{Guid.NewGuid():N}/terminals", token);
        Assert.Equal(HttpStatusCode.NotFound, unknownSession.StatusCode);
        Assert.Equal("not_found", await ErrorCodeAsync(unknownSession, token));

        using var unknownTerminal = await fixture.PostInterruptAsync(owner, Guid.NewGuid().ToString("N"), token);
        Assert.Equal(HttpStatusCode.NotFound, unknownTerminal.StatusCode);
        Assert.Equal("terminal_session_not_found", await ErrorCodeAsync(unknownTerminal, token));
    }

    [Fact(Timeout = 30_000)]
    public async Task ClosingTheSessionEndsTheStreamWithAClosedFrame()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TerminalViewFixture.StartAsync(token);
        var owner = fixture.Manager.Id;
        var run = await fixture.StartPersistentAsync(owner, token);

        using var socket = await fixture.ConnectAsync(owner, run.SessionId, token);
        var first = await ReceiveAsync(socket, token);
        Assert.Equal("terminal.snapshot", first.GetProperty("type").GetString());

        var other = fixture.Manager.StartNew();
        using var foreign = await fixture.Client.DeleteAsync(
            $"/v1/agent/sessions/{other.Value:N}/terminals/{run.SessionId}", token);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("terminal_session_not_found", await ErrorCodeAsync(foreign, token));

        fixture.Process.Emit("last screen before close");
        await fixture.ReceiveUntilAsync(socket, body => ContainsLine(body, "last screen before close"), token);
        fixture.Process.ExitCodeOnDispose = 17;
        var path = $"/v1/agent/sessions/{owner.Value:N}/terminals/{run.SessionId}";
        using var answer = await fixture.Client.DeleteAsync(path, token);
        Assert.Equal(HttpStatusCode.NoContent, answer.StatusCode);
        using var gone = await fixture.Client.DeleteAsync(path, token);
        Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
        var closed = await fixture.ReceiveUntilAsync(
            socket,
            body => body.GetProperty("type").GetString() == "terminal.closed",
            token);
        Assert.Equal("terminal.closed", closed.GetProperty("type").GetString());
        Assert.Equal("closed", closed.GetProperty("state").GetString());
        Assert.Equal(17, closed.GetProperty("exitCode").GetInt32());
        Assert.True(ContainsLine(closed, "last screen before close"));
        await ExpectSocketCloseAsync(socket, token);
    }

    [Theory(Timeout = 30_000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NaturalExitDrainsFinalOutputAndPublishesTheExitCode(bool oneShot)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TerminalViewFixture.StartAsync(token);
        var owner = fixture.Manager.Id;
        var run = await fixture.Terminals.RunOnceAsync(
            owner, "sh", [], oneShot ? TimeSpan.Zero : null, new TerminalSnapshotRequest(), token);

        using var socket = await fixture.ConnectAsync(owner, run.SessionId, token);
        Assert.Equal("terminal.snapshot", (await ReceiveAsync(socket, token)).GetProperty("type").GetString());

        fixture.Process.RaiseExited(23);
        fixture.Process.Emit("last output after reaping");
        fixture.Process.EndOfOutput();

        var closed = await fixture.ReceiveUntilAsync(
            socket, body => body.GetProperty("type").GetString() == "terminal.closed", token);
        Assert.Equal("closed", closed.GetProperty("state").GetString());
        Assert.Equal(23, closed.GetProperty("exitCode").GetInt32());
        Assert.True(ContainsLine(closed, "last output after reaping"));
        await ExpectSocketCloseAsync(socket, token);
    }

    private static bool ContainsLine(JsonElement frame, string text) =>
        frame.GetProperty("lines").EnumerateArray().Any(row => row.GetProperty("text").GetString() == text);

    private static async Task ExpectSocketCloseAsync(ClientWebSocket socket, CancellationToken token)
    {
        var result = await socket.ReceiveAsync(new byte[1024].AsMemory(), token);
        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, token);
    }

    [Fact(Timeout = 30_000)]
    public async Task ViewerResizeAppliesToThePtyAndAnswersAFullRedraw()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TerminalViewFixture.StartAsync(token);
        var owner = fixture.Manager.Id;
        var other = fixture.Manager.StartNew();
        var run = await fixture.StartPersistentAsync(owner, token);

        using var resized = await fixture.PostResizeAsync(owner, run.SessionId, 100, 40, token);
        Assert.Equal(HttpStatusCode.OK, resized.StatusCode);
        var frame = await resized.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("terminal.frame", frame.GetProperty("type").GetString());
        Assert.Equal(100, frame.GetProperty("columns").GetInt32());
        Assert.Equal(40, frame.GetProperty("rows").GetInt32());
        Assert.Equal(100, fixture.Process.Columns);
        Assert.Equal(40, fixture.Process.Rows);

        using var invalid = await fixture.PostResizeAsync(owner, run.SessionId, 0, 40, token);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("invalid_request", await ErrorCodeAsync(invalid, token));

        using var foreign = await fixture.PostResizeAsync(other, run.SessionId, 100, 40, token);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("terminal_session_not_found", await ErrorCodeAsync(foreign, token));
    }

    [Fact(Timeout = 30_000)]
    public async Task ViewerScrollbackKeepsOnlyBoundedOutputAboveItsScreen()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        await using var fixture = await TerminalViewFixture.StartAsync(token);
        var owner = fixture.Manager.Id;
        var other = fixture.Manager.StartNew();
        var run = await fixture.StartPersistentAsync(owner, token);
        using var socket = await fixture.ConnectAsync(owner, run.SessionId, token);
        var screen = await ReceiveAsync(socket, token);
        var height = screen.GetProperty("rows").GetInt32();
        var total = height + TerminalSession.ScrollbackLines + 5;
        fixture.Process.Emit(string.Join("\r\n", Enumerable.Range(0, total).Select(static i => $"line {i}")));
        await fixture.ReceiveUntilAsync(socket,
            body => body.GetProperty("lines").EnumerateArray()
                .Any(row => row.GetProperty("text").GetString() == $"line {total - 1}"),
            token);

        using var foreign = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{other.Value:N}/terminals/{run.SessionId}/scrollback", token);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
        Assert.Equal("terminal_session_not_found", await ErrorCodeAsync(foreign, token));

        using var response = await fixture.Client.GetAsync(
            $"/v1/agent/sessions/{owner.Value:N}/terminals/{run.SessionId}/scrollback", token);
        response.EnsureSuccessStatusCode();
        var history = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        var lines = history.GetProperty("lines").EnumerateArray().Select(static line => line.GetString());
        Assert.Equal(Enumerable.Range(5, TerminalSession.ScrollbackLines).Select(static i => $"line {i}"),
            lines);
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response, CancellationToken token)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>(token);
        return body.GetProperty("code").GetString();
    }

    private static async Task<JsonElement> ReceiveAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(), token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) break;
        }

        using var document = JsonDocument.Parse(message.ToArray());
        return document.RootElement.Clone();
    }

    private sealed class TerminalViewFixture : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly FrontendHost _host;
        private readonly TemporaryWorkspace _workspace;
        private readonly FrontendOptions _options;

        private TerminalViewFixture(
            WebApplication application,
            FrontendHost host,
            MaieuticsAgentSessionManager manager,
            TerminalRegistry terminals,
            FakeTerminalProcess process,
            TemporaryWorkspace workspace,
            FrontendOptions options)
        {
            _application = application;
            _host = host;
            _workspace = workspace;
            _options = options;
            Manager = manager;
            Terminals = terminals;
            Process = process;
            Client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{options.Port}") };
            Client.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", options.Token);
        }

        internal MaieuticsAgentSessionManager Manager { get; }

        internal TerminalRegistry Terminals { get; }

        internal FakeTerminalProcess Process { get; }

        internal HttpClient Client { get; }

        internal async Task<TerminalRunResult> StartPersistentAsync(
            AgentSessionId owner,
            CancellationToken cancellationToken)
        {
            return await Terminals.RunOnceAsync(
                owner,
                "sh",
                [],
                null,
                new TerminalSnapshotRequest(),
                cancellationToken);
        }

        internal async Task<ClientWebSocket> ConnectAsync(
            AgentSessionId owner,
            string terminalId,
            CancellationToken cancellationToken)
        {
            var socket = new ClientWebSocket();
            var url = new Uri(
                $"ws://127.0.0.1:{_options.Port}/v1/agent/sessions/{owner.Value:N}/terminals/{terminalId}/stream?token={_options.Token}");
            await socket.ConnectAsync(url, cancellationToken);
            return socket;
        }

        internal async Task<JsonElement> ReceiveUntilAsync(
            ClientWebSocket socket,
            Func<JsonElement, bool> predicate,
            CancellationToken cancellationToken)
        {
            while (true)
            {
                var frame = await ReceiveAsync(socket, cancellationToken);
                if (predicate(frame)) return frame;
            }
        }

        internal Task<HttpResponseMessage> PostInputAsync(
            AgentSessionId owner,
            string terminalId,
            string text,
            CancellationToken cancellationToken)
        {
            return Client.PostAsJsonAsync(
                $"/v1/agent/sessions/{owner.Value:N}/terminals/{terminalId}/input",
                new { text },
                cancellationToken);
        }

        internal Task<HttpResponseMessage> PostInterruptAsync(
            AgentSessionId owner,
            string terminalId,
            CancellationToken cancellationToken)
        {
            return Client.PostAsync(
                $"/v1/agent/sessions/{owner.Value:N}/terminals/{terminalId}/interrupt",
                content: null,
                cancellationToken);
        }

        internal Task<HttpResponseMessage> PostResizeAsync(
            AgentSessionId owner,
            string terminalId,
            int columns,
            int rows,
            CancellationToken cancellationToken)
        {
            return Client.PostAsJsonAsync(
                $"/v1/agent/sessions/{owner.Value:N}/terminals/{terminalId}/resize",
                new { columns, rows },
                cancellationToken);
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

        internal static async Task<TerminalViewFixture> StartAsync(CancellationToken cancellationToken)
        {
            var workspace = TemporaryWorkspace.Create();
            var process = new FakeTerminalProcess();
            var terminals = new TerminalRegistry(
                SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)),
                new TerminalOptions { SettleTimeout = TimeSpan.FromMilliseconds(500) },
                new FakeTerminalProcessFactory(process),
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

            var options = FrontendOptions.Create(Path.Combine(
                Path.GetTempPath(), $"maieutics-frontend-terminal-{Guid.NewGuid():N}.json"));
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, options.Port));
            var application = builder.Build();
            application.UseWebSockets();
            var host = FrontendHost.CreateForTesting(
                options,
                service,
                turnQueue,
                NullLogger<FrontendHost>.Instance,
                terminals: terminals);
            host.MapEndpoints(application);
            await application.StartAsync(cancellationToken);
            return new TerminalViewFixture(
                application, host, manager, terminals, process, workspace, options);
        }
    }
}

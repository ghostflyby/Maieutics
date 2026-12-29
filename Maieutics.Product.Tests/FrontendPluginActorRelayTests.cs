using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Control;
using Maieutics.DenoRepl;
using Maieutics.Frontend;
using Maieutics.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class FrontendPluginActorRelayTests
{
    [Fact]
    public void Manifest_ParsesAndValidatesFrontendActors()
    {
        var root = Path.Combine(Path.GetTempPath(), $"mc-fa-manifest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(root, "main.ts"), "export {};");
            File.WriteAllText(Path.Combine(root, "worker2.ts"), "export {};");

            // 1. Valid single-worker implicit worker resolution
            File.WriteAllText(Path.Combine(root, "maieutics.json"), """
                {
                  "entrypoints": { "worker": { "./main": ["./main.ts"] } },
                  "frontendActors": {
                    "counter": { "actor": "counter" }
                  }
                }
                """);
            Assert.True(PluginManifest.TryLoad(root, out var single, out var error), error);
            Assert.NotNull(single);
            var endpoint = Assert.Single(single.FrontendActors);
            Assert.Equal("counter", endpoint.Name);
            Assert.Equal("./main", endpoint.Worker);
            Assert.Equal("counter", endpoint.Actor);

            // 2. Multi-worker requires explicit worker
            File.WriteAllText(Path.Combine(root, "maieutics.json"), """
                {
                  "entrypoints": {
                    "worker": {
                      "./main": ["./main.ts"],
                      "./aux": ["./worker2.ts"]
                    }
                  },
                  "frontendActors": {
                    "counter": { "actor": "counter" }
                  }
                }
                """);
            Assert.False(PluginManifest.TryLoad(root, out _, out error));
            Assert.Contains("must specify 'worker'", error);

            // 3. Multi-worker with explicit worker succeeds
            File.WriteAllText(Path.Combine(root, "maieutics.json"), """
                {
                  "entrypoints": {
                    "worker": {
                      "./main": ["./main.ts"],
                      "./aux": ["./worker2.ts"]
                    }
                  },
                  "frontendActors": {
                    "counter": { "worker": "./aux", "actor": "counterActor" }
                  }
                }
                """);
            Assert.True(PluginManifest.TryLoad(root, out var multi, out error), error);
            Assert.NotNull(multi);
            var explicitEndpoint = Assert.Single(multi.FrontendActors);
            Assert.Equal("./aux", explicitEndpoint.Worker);
            Assert.Equal("counterActor", explicitEndpoint.Actor);

            // 4. Reject unknown worker
            File.WriteAllText(Path.Combine(root, "maieutics.json"), """
                {
                  "entrypoints": { "worker": { "./main": ["./main.ts"] } },
                  "frontendActors": {
                    "counter": { "worker": "./missing", "actor": "counter" }
                  }
                }
                """);
            Assert.False(PluginManifest.TryLoad(root, out _, out error));
            Assert.Contains("does not name a declared worker export", error);

            // 5. Reject invalid endpoint name
            File.WriteAllText(Path.Combine(root, "maieutics.json"), """
                {
                  "entrypoints": { "worker": { "./main": ["./main.ts"] } },
                  "frontendActors": {
                    "Bad_Name": { "actor": "counter" }
                  }
                }
                """);
            Assert.False(PluginManifest.TryLoad(root, out _, out error));
            Assert.Contains("invalid frontend actor endpoint name", error);

            // 6. Reject invalid JS actor identifier
            File.WriteAllText(Path.Combine(root, "maieutics.json"), """
                {
                  "entrypoints": { "worker": { "./main": ["./main.ts"] } },
                  "frontendActors": {
                    "counter": { "actor": "123-invalid" }
                  }
                }
                """);
            Assert.False(PluginManifest.TryLoad(root, out _, out error));
            Assert.Contains("valid JS export name", error);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DeclarationFingerprint_AndReview_CoverFrontendActors()
    {
        var baseDescriptor = new PluginDescriptor(
            "demo", "demo", "/tmp/demo",
            [new PluginWorkerDescriptor("./main", "file:///tmp/demo/main.ts")],
            new PluginPermissionGrants(
                PluginPermissionGrant.None, PluginPermissionGrant.None, PluginPermissionGrant.None,
                PluginPermissionGrant.None, PluginPermissionGrant.None, PluginPermissionGrant.None,
                PluginPermissionGrant.None, PluginPermissionGrant.None),
            null, [], [], [], [], [], [], [], [], false);

        var withActorA = baseDescriptor with
        {
            FrontendActors = [new PluginFrontendActorDescriptor("math", "./main", "math")]
        };
        var withActorB = baseDescriptor with
        {
            FrontendActors = [new PluginFrontendActorDescriptor("math", "./main", "mathV2")]
        };

        var fpBase = PluginDeclarationFingerprint.Compute(baseDescriptor);
        var fpA = PluginDeclarationFingerprint.Compute(withActorA);
        var fpB = PluginDeclarationFingerprint.Compute(withActorB);
        Assert.NotEqual(fpBase, fpA);
        Assert.NotEqual(fpA, fpB);

        var items = PluginDeclarationFingerprint.Describe(withActorA);
        Assert.Contains(items, item =>
            item.Kind == "frontendActor" &&
            item.Name == "math" &&
            item.Value == "./main → math");

        var actorOnly = baseDescriptor with
        {
            Workers = [],
            FrontendActors = [new PluginFrontendActorDescriptor("math", "./main", "math")]
        };
        Assert.False(PluginDeclarationFingerprint.IsApprovalExempt(actorOnly));
    }

    [Fact(Timeout = 30_000)]
    public async Task Relay_EnforcesAuth_Approval_BinaryOnly_Size_Rate_Concurrency_Backpressure_AndRevocation()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await FakeHostRelayFixture.StartAsync(
            time,
            maxRelaysPerPlugin: 2,
            maxRelaysGlobal: 4,
            maxFrameBytes: 256,
            maxMessagesPerSecond: 3,
            outboundQueueCapacity: 2,
            deadline.Token);

        // 1. Unauthenticated request is rejected with 401
        using (var unauthorized = await fixture.HttpClient.GetAsync("/v1/plugins/demo/actors/math/ws", deadline.Token))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
        }

        // 2. Authenticated non-WebSocket request returns 400
        using (var request = new HttpRequestMessage(HttpMethod.Get, "/v1/plugins/demo/actors/math/ws"))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Token);
            using var badReq = await fixture.HttpClient.SendAsync(request, deadline.Token);
            Assert.Equal(HttpStatusCode.BadRequest, badReq.StatusCode);
        }

        // 3. Unapproved plugin cannot open relay (404)
        using (var unapproved = new ClientWebSocket())
        {
            var ex = await Assert.ThrowsAsync<WebSocketException>(() =>
                unapproved.ConnectAsync(fixture.RelayUri("demo", "math"), deadline.Token));
            Assert.Contains("404", ex.Message);
        }

        // Approve plugin and wait for fake host to be attached
        await fixture.ApprovePluginAsync("demo", deadline.Token);

        // 4. Undeclared endpoint is rejected (404)
        using (var undeclared = new ClientWebSocket())
        {
            var ex = await Assert.ThrowsAsync<WebSocketException>(() =>
                undeclared.ConnectAsync(fixture.RelayUri("demo", "other"), deadline.Token));
            Assert.Contains("404", ex.Message);
        }

        // 5. Text frame is rejected with PolicyViolation
        using (var textClient = new ClientWebSocket())
        {
            await textClient.ConnectAsync(fixture.RelayUri("demo", "math"), deadline.Token);
            var openFrame = await fixture.ReadHostFrameAsync(deadline.Token);
            Assert.Equal(ActorWireProtocol.RelayOpenType, openFrame.Header.Type);
            Assert.Equal("demo", openFrame.Header.PluginId);
            Assert.Equal("./main", openFrame.Header.ExportName);
            Assert.Equal("math", openFrame.Header.Actor);

            await textClient.SendAsync(
                Encoding.UTF8.GetBytes("{\"not\":\"binary\"}"),
                WebSocketMessageType.Text,
                true,
                deadline.Token);
            var closeResult = await ReceiveCloseAsync(textClient, deadline.Token);
            Assert.Equal(WebSocketCloseStatus.PolicyViolation, closeResult.CloseStatus);
            var closeNotify = await fixture.ReadHostFrameAsync(deadline.Token);
            Assert.Equal(ActorWireProtocol.RelayCloseType, closeNotify.Header.Type);
            Assert.Equal(openFrame.Header.RelayId, closeNotify.Header.RelayId);
        }

        // 6. Oversized binary frame (> 256 bytes) closes with MessageTooBig
        using (var bigClient = new ClientWebSocket())
        {
            await bigClient.ConnectAsync(fixture.RelayUri("demo", "math"), deadline.Token);
            var openFrame = await fixture.ReadHostFrameAsync(deadline.Token);
            Assert.Equal(ActorWireProtocol.RelayOpenType, openFrame.Header.Type);

            await bigClient.SendAsync(
                new byte[257],
                WebSocketMessageType.Binary,
                true,
                deadline.Token);
            var closeResult = await ReceiveCloseAsync(bigClient, deadline.Token);
            Assert.Equal(WebSocketCloseStatus.MessageTooBig, closeResult.CloseStatus);
            var closeNotify = await fixture.ReadHostFrameAsync(deadline.Token);
            Assert.Equal(ActorWireProtocol.RelayCloseType, closeNotify.Header.Type);
        }

        // 7. Rate limit (> 3 messages/sec) closes with PolicyViolation
        using (var rateClient = new ClientWebSocket())
        {
            await rateClient.ConnectAsync(fixture.RelayUri("demo", "math"), deadline.Token);
            var openFrame = await fixture.ReadHostFrameAsync(deadline.Token);
            Assert.Equal(ActorWireProtocol.RelayOpenType, openFrame.Header.Type);

            for (var i = 0; i < 4; i++)
            {
                await rateClient.SendAsync(
                    new[] { (byte)i },
                    WebSocketMessageType.Binary,
                    true,
                    deadline.Token);
            }
            // Drain the 3 admitted frames + final close notification
            var admitted = 0;
            while (true)
            {
                var frame = await fixture.ReadHostFrameAsync(deadline.Token);
                if (frame.Header.Type == ActorWireProtocol.RelayFrameType) admitted++;
                else if (frame.Header.Type == ActorWireProtocol.RelayCloseType) break;
            }
            Assert.Equal(3, admitted);
            var closeResult = await ReceiveCloseAsync(rateClient, deadline.Token);
            Assert.Equal(WebSocketCloseStatus.PolicyViolation, closeResult.CloseStatus);
        }

        // 8. Per-plugin concurrency quota (max 2) rejects 3rd with 429 and verifies revocation teardown
        using (var live1 = new ClientWebSocket())
        using (var live2 = new ClientWebSocket())
        {
            await live1.ConnectAsync(fixture.RelayUri("demo", "math"), deadline.Token);
            var open1 = await fixture.ReadHostFrameAsync(deadline.Token);
            await live2.ConnectAsync(fixture.RelayUri("demo", "math"), deadline.Token);
            var open2 = await fixture.ReadHostFrameAsync(deadline.Token);

            // 3rd concurrent relay exceeds per-plugin quota (2) → 429
            using (var third = new ClientWebSocket())
            {
                var ex = await Assert.ThrowsAsync<WebSocketException>(() =>
                    third.ConnectAsync(fixture.RelayUri("demo", "math"), deadline.Token));
                Assert.Contains("429", ex.Message);
            }

            // Bidirectional native binary frame round-trip on live1
            var rawPayload = new byte[] { 0x00, 0x01, 0x7f, 0x80, 0xff };
            await live1.SendAsync(rawPayload, WebSocketMessageType.Binary, true, deadline.Token);
            var relayedToHost = await fixture.ReadHostFrameAsync(deadline.Token);
            Assert.Equal(ActorWireProtocol.RelayFrameType, relayedToHost.Header.Type);
            Assert.Equal(open1.Header.RelayId, relayedToHost.Header.RelayId);
            Assert.Equal(rawPayload, relayedToHost.Payload);

            var replyPayload = new byte[] { 0xff, 0xfe, 0x80, 0x7f, 0x00 };
            await fixture.SendHostFrameAsync(
                new ActorWireHeader(
                    Version: ActorWireProtocol.Version,
                    Type: ActorWireProtocol.RelayFrameType,
                    RelayId: open1.Header.RelayId),
                replyPayload,
                deadline.Token);
            var received = await ReceiveBinaryAsync(live1, deadline.Token);
            Assert.Equal(replyPayload, received);

            // Revoking approval immediately tears down both live WebSockets with PolicyViolation
            await fixture.RevokePluginAsync("demo", deadline.Token);

            var close1 = await ReceiveCloseAsync(live1, deadline.Token);
            var close2 = await ReceiveCloseAsync(live2, deadline.Token);
            Assert.Equal(WebSocketCloseStatus.PolicyViolation, close1.CloseStatus);
            Assert.Equal(WebSocketCloseStatus.PolicyViolation, close2.CloseStatus);

            var closedIds = new HashSet<string>(StringComparer.Ordinal);
            while (closedIds.Count < 2)
            {
                var frame = await fixture.ReadHostFrameAsync(deadline.Token);
                if (frame.Header.Type == ActorWireProtocol.RelayCloseType && frame.Header.RelayId is { } id)
                    closedIds.Add(id);
            }
            Assert.NotNull(open1.Header.RelayId);
            Assert.NotNull(open2.Header.RelayId);
            Assert.Contains(open1.Header.RelayId, closedIds);
            Assert.Contains(open2.Header.RelayId, closedIds);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task Relay_OutboundBackpressureOverflow_ClosesWithPolicyViolation()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await FakeHostRelayFixture.StartAsync(
            time,
            maxRelaysPerPlugin: 4,
            maxRelaysGlobal: 8,
            maxFrameBytes: 64 * 1024,
            maxMessagesPerSecond: 128,
            outboundQueueCapacity: 1,
            deadline.Token);

        await fixture.ApprovePluginAsync("demo", deadline.Token);

        using var slowClient = new ClientWebSocket();
        await slowClient.ConnectAsync(fixture.RelayUri("demo", "math"), deadline.Token);
        var openFrame = await fixture.ReadHostFrameAsync(deadline.Token);
        Assert.Equal(ActorWireProtocol.RelayOpenType, openFrame.Header.Type);
        Assert.NotNull(openFrame.Header.RelayId);

        // Push 64 KiB binary frames rapidly without draining on slowClient so Kestrel's
        // socket send stalls and the capacity-1 Wait channel saturates, returning false
        // from TryWrite and closing with PolicyViolation instead of silently dropping frames.
        var chunk = new byte[64 * 1024];
        Array.Fill(chunk, (byte)0x42);
        var closeObserved = false;
        string? closeMessage = null;
        for (var i = 0; i < 64 && !closeObserved; i++)
        {
            await fixture.SendHostFrameAsync(
                new ActorWireHeader(
                    Version: ActorWireProtocol.Version,
                    Type: ActorWireProtocol.RelayFrameType,
                    RelayId: openFrame.Header.RelayId),
                chunk,
                deadline.Token);
            if (fixture.TryReadHostFrame(out var hostMsg) &&
                hostMsg.Header.Type == ActorWireProtocol.RelayCloseType &&
                hostMsg.Header.RelayId == openFrame.Header.RelayId)
            {
                closeObserved = true;
                closeMessage = hostMsg.Header.Message;
            }
        }

        if (!closeObserved)
        {
            while (true)
            {
                var hostMsg = await fixture.ReadHostFrameAsync(deadline.Token);
                if (hostMsg.Header.Type == ActorWireProtocol.RelayCloseType &&
                    hostMsg.Header.RelayId == openFrame.Header.RelayId)
                {
                    closeObserved = true;
                    closeMessage = hostMsg.Header.Message;
                    break;
                }
            }
        }

        Assert.True(closeObserved);
        Assert.Contains("backpressure", closeMessage ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        // Drain any frames already queued in the TCP buffer until the socket closes (PolicyViolation
        // if TCP send buffer had room for the close frame, or aborted reset if TCP send was stalled).
        var recvBuffer = new byte[64 * 1024];
        try
        {
            while (true)
            {
                var result = await slowClient.ReceiveAsync(recvBuffer, deadline.Token);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    Assert.Equal(WebSocketCloseStatus.PolicyViolation, result.CloseStatus);
                    if (slowClient.State == WebSocketState.CloseReceived)
                        await slowClient.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ack", deadline.Token);
                    break;
                }
            }
        }
        catch (WebSocketException)
        {
            // Canceling a stalled TCP send aborts the WebSocket cleanly instead of silently dropping frames.
            Assert.NotEqual(WebSocketState.Open, slowClient.State);
        }
    }

    [Fact(Timeout = 30_000)]
    public async Task PluginPageLease_StreamsActiveAndRevokedEvents_OnExternalApprovalRevocation()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await FakeHostRelayFixture.StartAsync(
            time,
            maxRelaysPerPlugin: 4,
            maxRelaysGlobal: 8,
            maxFrameBytes: 64 * 1024,
            maxMessagesPerSecond: 128,
            outboundQueueCapacity: 4,
            deadline.Token);

        await fixture.ApprovePluginAsync("demo", deadline.Token);

        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/plugins/demo/page-lease");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Token);
        using var response = await fixture.HttpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            deadline.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);

        await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);

        var eventLine = await reader.ReadLineAsync(deadline.Token);
        var dataLine = await reader.ReadLineAsync(deadline.Token);
        _ = await reader.ReadLineAsync(deadline.Token);
        Assert.Equal("event: active", eventLine);
        Assert.NotNull(dataLine);
        Assert.Contains("\"pluginId\":\"demo\"", dataLine);
        Assert.Contains("\"fingerprint\":", dataLine);
        Assert.Contains("\"pageUrl\":\"/plugin-ui/demo/", dataLine);

        // External revocation (e.g. %plugin revoke or another client) immediately pushes event: revoked
        await fixture.RevokePluginAsync("demo", deadline.Token);

        var revokedEvent = await reader.ReadLineAsync(deadline.Token);
        var revokedData = await reader.ReadLineAsync(deadline.Token);
        Assert.Equal("event: revoked", revokedEvent);
        Assert.NotNull(revokedData);
        Assert.Contains("approval_revoked", revokedData);
    }

    [Fact(Timeout = 20_000)]
    public async Task Relay_OutboundBackpressureOverflow_WithBlockingWebSocket_ClosesWithPolicyViolation()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));

        var time = new FakeTimeProvider(new DateTimeOffset(2026, 6, 1, 0, 0, 0, TimeSpan.Zero));
        await using var fixture = await FakeHostRelayFixture.StartAsync(
            time,
            maxRelaysPerPlugin: 4,
            maxRelaysGlobal: 8,
            maxFrameBytes: 64 * 1024,
            maxMessagesPerSecond: 128,
            outboundQueueCapacity: 1,
            deadline.Token);

        await fixture.ApprovePluginAsync("demo", deadline.Token);
        var target = await fixture.ResolveTargetAsync("demo", "math", deadline.Token);
        Assert.NotNull(target);

        const string relayId = "deterministic-backpressure-relay";
        using var socket = new BlockingSendWebSocket();
        var sessionTask = fixture.Relay.RunRelayWebSocketAsync(socket, target, relayId, deadline.Token);

        var openFrame = await fixture.ReadHostFrameAsync(deadline.Token);
        Assert.Equal(ActorWireProtocol.RelayOpenType, openFrame.Header.Type);
        Assert.Equal(relayId, openFrame.Header.RelayId);

        // Frame 1 enters WriteOutboundAsync and blocks deterministically inside BlockingSendWebSocket.SendAsync.
        var payload = new byte[] { 0x01, 0x02, 0x03, 0x04 };
        await fixture.SendHostFrameAsync(
            new ActorWireHeader(ActorWireProtocol.Version, ActorWireProtocol.RelayFrameType, RelayId: relayId),
            payload,
            deadline.Token);
        await socket.FirstSendStarted.WaitAsync(deadline.Token);

        // Frame 2 fills the single bounded channel slot; frame 3 deterministically saturates TryWrite.
        await fixture.SendHostFrameAsync(
            new ActorWireHeader(ActorWireProtocol.Version, ActorWireProtocol.RelayFrameType, RelayId: relayId),
            payload,
            deadline.Token);
        await fixture.SendHostFrameAsync(
            new ActorWireHeader(ActorWireProtocol.Version, ActorWireProtocol.RelayFrameType, RelayId: relayId),
            payload,
            deadline.Token);

        await sessionTask.WaitAsync(deadline.Token);

        Assert.Equal(WebSocketCloseStatus.PolicyViolation, socket.CloseStatus);
        Assert.Contains("backpressure", socket.CloseStatusDescription ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var closeFrame = await fixture.ReadHostFrameAsync(deadline.Token);
        Assert.Equal(ActorWireProtocol.RelayCloseType, closeFrame.Header.Type);
        Assert.Equal(relayId, closeFrame.Header.RelayId);
        Assert.Contains("backpressure", closeFrame.Header.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = 60_000)]
    public async Task Relay_EndToEnd_WithRealDenoPluginHost_ForwardsBinaryActorFrames_AndTearsDownOnRevocation()
    {
        if (OperatingSystem.IsWindows())
            Assert.Skip("The real Deno plugin host attaches over the Unix-socket control test harness.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));

        var pluginsRoot = Path.Combine(Path.GetTempPath(), $"mc-relay-e2e-{Guid.NewGuid():N}");
        var pluginDataRoot = Path.Combine(Path.GetTempPath(), $"mc-relay-e2e-data-{Guid.NewGuid():N}");
        var pluginDir = Path.Combine(pluginsRoot, "relay-e2e");
        Directory.CreateDirectory(pluginDir);

        await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "deno.json"), """
            { "imports": { "@test/relay-e2e": "./relay-e2e" } }
            """, deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "maieutics.json"), """
            { "entrypoints": {} }
            """, deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(pluginDir, "deno.json"), """
            {
              "name": "@test/relay-e2e",
              "version": "0.1.0",
              "permissions": { "default": { "read": ["./"] } }
            }
            """, deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(pluginDir, "maieutics.json"), """
            {
              "entrypoints": { "worker": { "./main": ["./main.ts"] } },
              "frontendActors": {
                "math": { "actor": "math" }
              }
            }
            """, deadline.Token);
        await File.WriteAllTextAsync(Path.Combine(pluginDir, "main.ts"), """
            import { defineActor } from "@maieutics/plugin-sdk";
            export const math = defineActor({
              add(a: number, b: number): number {
                return a + b;
              },
              echoBytes(bytes: Uint8Array): Uint8Array {
                return new Uint8Array(bytes.map((b) => b ^ 0x55));
              },
            });
            """, deadline.Token);

        var socketPath = ReplControlHost.CreateSocketPath(TestApplicationPaths.Default);
        var sessionRegistry = new ReplControlSessionRegistry();
        var manager = new PluginHostManager(
            pluginsRoot,
            pluginDataRoot,
            socketPath,
            new DenoReplOptions(),
            new PluginHostModule(TestApplicationPaths.DenoModuleCache),
            sessionRegistry,
            NullLogger<PluginHostManager>.Instance,
            NullLoggerFactory.Instance,
            TimeProvider.System,
            pluginApprovalsPath: PluginApprovalSeeds.SeedPlugins(pluginDir));
        var controlHost = new ReplControlHost(
            socketPath,
            sessionRegistry,
            NullLogger<ReplControlHost>.Instance,
            pluginHosts: manager);
        var controlApp = await ReplControlTestHost.StartAsync(socketPath, controlHost, deadline.Token);

        var frontendOptions = FrontendOptions.Create(Path.Combine(
            Path.GetTempPath(), $"mc-relay-e2e-front-{Guid.NewGuid():N}.json"));
        var agentManager = new MaieuticsAgentSessionManager(
            new FixedProfileProvider(new AgentRunProfile(
                new StubChatClient(), new AgentSessionOptions())),
            familiesRoot: null,
            storeFactory: null,
            NullLogger<MaieuticsAgentSessionManager>.Instance);
        var service = new FrontendSessionService(
            agentManager,
            MaieuticsCommandExecutor.CreateForTesting(sessionManager: agentManager),
            new FrontendDenoReplPresentationRouter(),
            NullLogger<FrontendSessionService>.Instance,
            new SearchTextProjector());
        var turnQueue = new FrontendTurnQueue(service, agentManager, NullLogger<FrontendTurnQueue>.Instance);
        var relay = new FrontendPluginActorRelay(
            manager,
            TimeProvider.System,
            NullLogger<FrontendPluginActorRelay>.Instance);
        var frontendHost = FrontendHost.CreateForTesting(
            frontendOptions,
            service,
            turnQueue,
            NullLogger<FrontendHost>.Instance,
            pluginHosts: manager,
            pluginActorRelay: relay);

        var webBuilder = WebApplication.CreateBuilder();
        webBuilder.Logging.ClearProviders();
        webBuilder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, frontendOptions.Port));
        var webApp = webBuilder.Build();
        webApp.UseWebSockets();
        frontendHost.MapEndpoints(webApp);

        try
        {
            await webApp.StartAsync(deadline.Token);
            var hostAttached = manager.HostConnectionAttached;
            await manager.StartAsync(deadline.Token);
            await manager.WaitUntilReadyAsync(deadline.Token);
            await hostAttached.WaitAsync(deadline.Token);
            await manager.WaitForInitialRegistryAsync(deadline.Token);

            var wsUrl = $"ws://127.0.0.1:{frontendOptions.Port}/v1/plugins/relay-e2e/actors/math/ws?token={Uri.EscapeDataString(frontendOptions.Token)}";
            var clientModule = new Uri(Path.GetFullPath(
                Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "deno", "maieutics-output-client", "pluginActorRelay.ts")))
                .AbsoluteUri;

            // Run a real Deno client using connectRelayedPluginActor (webSocketTransport + BINARY_GRAPH_CODEC + peerLimits)
            var probeScript = $$"""
                import { connectRelayedPluginActor } from {{JsonSerializer.Serialize(clientModule)}};
                const socket = new WebSocket({{JsonSerializer.Serialize(wsUrl)}});
                const client = await connectRelayedPluginActor(socket, "math");
                const sum = await client.actor.add(19, 23);
                const bytes = await client.actor.echoBytes(new Uint8Array([0x00, 0x55, 0xaa, 0xff]));
                console.log(JSON.stringify({ sum, bytes: Array.from(bytes) }));
                await client.closed;
                console.log("CLOSED_AFTER_REVOKE");
                """;

            var denoInfo = new System.Diagnostics.ProcessStartInfo("deno")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            denoInfo.ArgumentList.Add("eval");
            denoInfo.ArgumentList.Add("--allow-net=127.0.0.1");
            denoInfo.ArgumentList.Add("--allow-read");
            denoInfo.ArgumentList.Add(probeScript);

            using var process = System.Diagnostics.Process.Start(denoInfo);
            Assert.NotNull(process);
            try
            {
                var firstLine = await process.StandardOutput.ReadLineAsync(deadline.Token);
                if (firstLine is null)
                {
                    var stderr = await process.StandardError.ReadToEndAsync(deadline.Token);
                    Assert.Fail($"Deno relay probe exited early without output. stderr: {stderr}");
                }

                using var parsed = JsonDocument.Parse(firstLine);
                Assert.Equal(42, parsed.RootElement.GetProperty("sum").GetInt32());
                var echoed = parsed.RootElement.GetProperty("bytes").EnumerateArray().Select(e => e.GetInt32()).ToArray();
                Assert.Equal([0x55, 0x00, 0xff, 0xaa], echoed);

                // Revoke approval while the live relayed connection is open and verify deterministic teardown
                await manager.RevokeAsync("relay-e2e", deadline.Token);

                var secondLine = await process.StandardOutput.ReadLineAsync(deadline.Token);
                Assert.Equal("CLOSED_AFTER_REVOKE", secondLine);
                await process.WaitForExitAsync(deadline.Token);
                Assert.Equal(0, process.ExitCode);
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            await relay.DisposeAsync();
            await frontendHost.DisposeAsync();
            await webApp.StopAsync(CancellationToken.None);
            await webApp.DisposeAsync();
            await manager.DisposeAsync();
            await controlApp.DisposeAsync();
            await TempArea.DeleteAsync(pluginsRoot, CancellationToken.None);
            await TempArea.DeleteAsync(pluginDataRoot, CancellationToken.None);
        }
    }

    private static async Task<WebSocketReceiveResult> ReceiveCloseAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[1024];
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, cancellationToken);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State == WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ack", cancellationToken);
                return result;
            }
        }
    }

    private static async Task<byte[]> ReceiveBinaryAsync(
        ClientWebSocket socket,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        var result = await socket.ReceiveAsync(buffer, cancellationToken);
        Assert.Equal(WebSocketMessageType.Binary, result.MessageType);
        Assert.True(result.EndOfMessage);
        return buffer[..result.Count];
    }

    private sealed class FakeHostRelayFixture : IAsyncDisposable
    {
        private readonly WebApplication _frontendApp;
        private readonly WebApplication _fakeControlApp;
        private readonly PluginHostManager _manager;
        private readonly FrontendHost _frontendHost;
        private readonly FrontendPluginActorRelay _relay;
        private readonly MaieuticsAgentSessionManager _agentManager;
        private readonly ClientWebSocket _fakeHostSocket;
        private readonly Channel<(ActorWireHeader Header, byte[] Payload)> _hostReceived;
        private readonly Task _hostReceiveLoop;
        private readonly Task _attachTask;
        private readonly HttpClient _httpClient;
        private readonly CancellationTokenSource _hostCts = new();
        private readonly string _pluginsRoot;
        private readonly string _dataRoot;

        internal string FrontendBaseUrl { get; }
        internal string Token { get; }

        private FakeHostRelayFixture(
            WebApplication frontendApp,
            WebApplication fakeControlApp,
            PluginHostManager manager,
            FrontendHost frontendHost,
            FrontendPluginActorRelay relay,
            MaieuticsAgentSessionManager agentManager,
            ClientWebSocket fakeHostSocket,
            Channel<(ActorWireHeader Header, byte[] Payload)> hostReceived,
            Task hostReceiveLoop,
            Task attachTask,
            string frontendBaseUrl,
            string token,
            string pluginsRoot,
            string dataRoot)
        {
            _frontendApp = frontendApp;
            _fakeControlApp = fakeControlApp;
            _manager = manager;
            _frontendHost = frontendHost;
            _relay = relay;
            _agentManager = agentManager;
            _fakeHostSocket = fakeHostSocket;
            _hostReceived = hostReceived;
            _hostReceiveLoop = hostReceiveLoop;
            _attachTask = attachTask;
            _httpClient = new HttpClient { BaseAddress = new Uri(frontendBaseUrl) };
            FrontendBaseUrl = frontendBaseUrl;
            Token = token;
            _pluginsRoot = pluginsRoot;
            _dataRoot = dataRoot;
        }

        internal HttpClient HttpClient => _httpClient;

        internal FrontendPluginActorRelay Relay => _relay;

        internal Task<FrontendActorRelayTarget?> ResolveTargetAsync(
            string pluginId,
            string endpoint,
            CancellationToken cancellationToken) =>
            _manager.ResolveOwnFrontendActorTargetAsync(pluginId, endpoint, null, cancellationToken);

        internal Uri RelayUri(string pluginId, string endpoint) =>
            new($"ws://127.0.0.1:{new Uri(FrontendBaseUrl).Port}/v1/plugins/{pluginId}/actors/{endpoint}/ws?token={Uri.EscapeDataString(Token)}");

        internal async Task ApprovePluginAsync(string pluginId, CancellationToken cancellationToken)
        {
            await _manager.ApproveAsync(pluginId, cancellationToken);
        }

        internal async Task RevokePluginAsync(string pluginId, CancellationToken cancellationToken)
        {
            await _manager.RevokeAsync(pluginId, cancellationToken);
        }

        internal async Task<(ActorWireHeader Header, byte[] Payload)> ReadHostFrameAsync(CancellationToken cancellationToken)
        {
            return await _hostReceived.Reader.ReadAsync(cancellationToken);
        }

        internal bool TryReadHostFrame(out (ActorWireHeader Header, byte[] Payload) frame) =>
            _hostReceived.Reader.TryRead(out frame);

        internal async Task SendHostFrameAsync(
            ActorWireHeader header,
            byte[] payload,
            CancellationToken cancellationToken)
        {
            var encoded = ActorWireProtocol.Encode(header, payload);
            await _fakeHostSocket.SendAsync(encoded, WebSocketMessageType.Binary, true, cancellationToken);
        }

        internal static async Task<FakeHostRelayFixture> StartAsync(
            TimeProvider timeProvider,
            int maxRelaysPerPlugin,
            int maxRelaysGlobal,
            int maxFrameBytes,
            int maxMessagesPerSecond,
            int outboundQueueCapacity,
            CancellationToken cancellationToken)
        {
            var pluginsRoot = Path.Combine(Path.GetTempPath(), $"mc-fake-relay-plugins-{Guid.NewGuid():N}");
            var dataRoot = Path.Combine(Path.GetTempPath(), $"mc-fake-relay-data-{Guid.NewGuid():N}");
            var demoDir = Path.Combine(pluginsRoot, "demo");
            Directory.CreateDirectory(demoDir);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "deno.json"), """
                { "imports": { "@test/demo": "./demo" } }
                """, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(pluginsRoot, "maieutics.json"), """
                { "entrypoints": {} }
                """, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(demoDir, "deno.json"), """
                {
                  "name": "@test/demo",
                  "version": "0.1.0",
                  "permissions": { "default": { "read": ["./"] } }
                }
                """, cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(demoDir, "main.ts"), "export {};", cancellationToken);
            await File.WriteAllTextAsync(Path.Combine(demoDir, "maieutics.json"), """
                {
                  "entrypoints": { "worker": { "./main": ["./main.ts"] } },
                  "frontendActors": {
                    "math": { "actor": "math" }
                  }
                }
                """, cancellationToken);

            var manager = new PluginHostManager(
                pluginsRoot,
                dataRoot,
                ReplControlHost.CreateSocketPath(TestApplicationPaths.Default),
                new DenoReplOptions(),
                new PluginHostModule(TestApplicationPaths.DenoModuleCache),
                new ReplControlSessionRegistry(),
                NullLogger<PluginHostManager>.Instance,
                NullLoggerFactory.Instance,
                timeProvider);
            await manager.StartAsync(cancellationToken);
            await manager.WaitUntilReadyAsync(cancellationToken);

            // Attach a loopback WebSocket directly as the plugin host connection (no Deno child process needed)
            var attachTcs = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            var controlOptions = FrontendOptions.Create(Path.Combine(
                Path.GetTempPath(), $"mc-fake-ctrl-{Guid.NewGuid():N}.json"));
            var controlBuilder = WebApplication.CreateBuilder();
            controlBuilder.Logging.ClearProviders();
            controlBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, controlOptions.Port));
            var controlApp = controlBuilder.Build();
            controlApp.UseWebSockets();
            var hostCts = new CancellationTokenSource();
            controlApp.Map("/attach", async ctx =>
            {
                using var ws = await ctx.WebSockets.AcceptWebSocketAsync();
                var attached = manager.AttachHostAsync(ws, hostCts.Token);
                attachTcs.TrySetResult(attached);
                await attached;
            });
            await controlApp.StartAsync(cancellationToken);

            var fakeHostSocket = new ClientWebSocket();
            await fakeHostSocket.ConnectAsync(new Uri($"ws://127.0.0.1:{controlOptions.Port}/attach"), cancellationToken);
            var attachTask = await attachTcs.Task.WaitAsync(cancellationToken);

            var received = Channel.CreateUnbounded<(ActorWireHeader Header, byte[] Payload)>();
            var receiveLoop = Task.Run(async () =>
            {
                var buffer = new byte[64 * 1024];
                try
                {
                    while (fakeHostSocket.State == WebSocketState.Open && !hostCts.IsCancellationRequested)
                    {
                        var result = await fakeHostSocket.ReceiveAsync(buffer, hostCts.Token);
                        if (result.MessageType == WebSocketMessageType.Close) break;
                        if (result.MessageType == WebSocketMessageType.Binary)
                        {
                            var bytes = buffer[..result.Count];
                            if (ActorWireProtocol.TryDecode(bytes, out var header, out var payload) && header is not null)
                                received.Writer.TryWrite((header, payload));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
                catch (WebSocketException)
                {
                }
                finally
                {
                    received.Writer.TryComplete();
                }
            }, CancellationToken.None);

            var frontendOptions = FrontendOptions.Create(Path.Combine(
                Path.GetTempPath(), $"mc-fake-front-{Guid.NewGuid():N}.json"));
            var agentManager = new MaieuticsAgentSessionManager(
                new FixedProfileProvider(new AgentRunProfile(
                    new StubChatClient(), new AgentSessionOptions())),
                familiesRoot: null,
                storeFactory: null,
                NullLogger<MaieuticsAgentSessionManager>.Instance);
            var service = new FrontendSessionService(
                agentManager,
                MaieuticsCommandExecutor.CreateForTesting(sessionManager: agentManager),
                new FrontendDenoReplPresentationRouter(),
                NullLogger<FrontendSessionService>.Instance,
                new SearchTextProjector());
            var turnQueue = new FrontendTurnQueue(service, agentManager, NullLogger<FrontendTurnQueue>.Instance);
            var relay = new FrontendPluginActorRelay(
                manager,
                timeProvider,
                NullLogger<FrontendPluginActorRelay>.Instance,
                maxRelaysPerPlugin: maxRelaysPerPlugin,
                maxRelaysGlobal: maxRelaysGlobal,
                maxFrameBytes: maxFrameBytes,
                maxMessagesPerSecond: maxMessagesPerSecond,
                outboundQueueCapacity: outboundQueueCapacity);
            var frontendHost = FrontendHost.CreateForTesting(
                frontendOptions,
                service,
                turnQueue,
                NullLogger<FrontendHost>.Instance,
                pluginSurface: new StubPageSurface(),
                pluginHosts: manager,
                pluginActorRelay: relay);

            var frontendBuilder = WebApplication.CreateBuilder();
            frontendBuilder.Logging.ClearProviders();
            frontendBuilder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, frontendOptions.Port));
            var frontendApp = frontendBuilder.Build();
            frontendApp.UseWebSockets();
            frontendHost.MapEndpoints(frontendApp);
            await frontendApp.StartAsync(cancellationToken);

            return new FakeHostRelayFixture(
                frontendApp,
                controlApp,
                manager,
                frontendHost,
                relay,
                agentManager,
                fakeHostSocket,
                received,
                receiveLoop,
                attachTask,
                $"http://127.0.0.1:{frontendOptions.Port}",
                frontendOptions.Token,
                pluginsRoot,
                dataRoot);
        }

        public async ValueTask DisposeAsync()
        {
            await _hostCts.CancelAsync();
            try
            {
                if (_fakeHostSocket.State == WebSocketState.Open)
                    await _fakeHostSocket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            }
            catch (Exception exception) when (
                exception is OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException)
            {
            }
            _fakeHostSocket.Dispose();
            try
            {
                await _hostReceiveLoop;
            }
            catch (Exception exception) when (
                exception is OperationCanceledException or WebSocketException or ObjectDisposedException)
            {
            }
            try
            {
                await _attachTask;
            }
            catch (Exception exception) when (
                exception is OperationCanceledException or WebSocketException or ObjectDisposedException)
            {
            }
            _httpClient.Dispose();
            await _relay.DisposeAsync();
            await _frontendHost.DisposeAsync();
            await _frontendApp.StopAsync(CancellationToken.None);
            await _frontendApp.DisposeAsync();
            await _fakeControlApp.StopAsync(CancellationToken.None);
            await _fakeControlApp.DisposeAsync();
            await _manager.DisposeAsync();
            await _agentManager.DisposeAsync();
            _hostCts.Dispose();
            await TempArea.DeleteAsync(_pluginsRoot, CancellationToken.None);
            await TempArea.DeleteAsync(_dataRoot, CancellationToken.None);
        }
    }

    private sealed class StubPageSurface : IFrontendPluginSurface
    {
        public FrontendPluginGateway? GetHttpGateway() => null;

        public IReadOnlyList<FrontendPluginSurfaceEntry> GetPluginSurfaces(string? workspaceRoot) =>
        [
            new FrontendPluginSurfaceEntry(
                "demo",
                "demo",
                "Approved",
                null,
                null,
                "http://127.0.0.1:43210/gw/plugins/demo/")
        ];

        public ValueTask PublishUiFormAsync(
            string pluginId,
            string? workspaceRoot,
            CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class BlockingSendWebSocket : WebSocket
    {
        private readonly TaskCompletionSource _firstSendStarted =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseSend =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _closed =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private WebSocketState _state = WebSocketState.Open;
        private WebSocketCloseStatus? _closeStatus;
        private string? _closeStatusDescription;

        internal Task FirstSendStarted => _firstSendStarted.Task;

        public override WebSocketCloseStatus? CloseStatus => _closeStatus;
        public override string? CloseStatusDescription => _closeStatusDescription;
        public override WebSocketState State => _state;
        public override string? SubProtocol => null;

        public override void Abort()
        {
            _state = WebSocketState.Aborted;
            _releaseSend.TrySetCanceled();
            _closed.TrySetResult();
        }

        public override Task CloseAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken) =>
            CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(
            WebSocketCloseStatus closeStatus,
            string? statusDescription,
            CancellationToken cancellationToken)
        {
            _closeStatus ??= closeStatus;
            _closeStatusDescription ??= statusDescription;
            _state = WebSocketState.Closed;
            _releaseSend.TrySetCanceled();
            _closed.TrySetResult();
            return Task.CompletedTask;
        }

        public override void Dispose() => Abort();

        public override async Task<WebSocketReceiveResult> ReceiveAsync(
            ArraySegment<byte> buffer,
            CancellationToken cancellationToken)
        {
            await _closed.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new WebSocketReceiveResult(
                0,
                WebSocketMessageType.Close,
                true,
                _closeStatus ?? WebSocketCloseStatus.NormalClosure,
                _closeStatusDescription);
        }

        public override async Task SendAsync(
            ArraySegment<byte> buffer,
            WebSocketMessageType messageType,
            bool endOfMessage,
            CancellationToken cancellationToken)
        {
            _firstSendStarted.TrySetResult();
            await _releaseSend.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

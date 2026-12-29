using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Frontend;
using Maieutics.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Maieutics.Product.Tests;

/// <summary>
///     Route-table-driven frontend authentication: every endpoint the frontend host
///     registers requires a bearer token or scoped UI grant, and a path whose spelling
///     differs only in case resolves through the same case-insensitive routing and is
///     authenticated the same way as its canonical form. The fixture boots a bare
///     <c>WebApplication</c> and maps the real <see cref="FrontendHost"/> onto it, so the
///     registered endpoint table contains exactly the frontend API surface and a newly
///     added route is exercised without maintaining a second list here.
/// </summary>
[Collection(ProductIntegrationCollection.Name)]
public sealed class FrontendRouteAuthenticationTests
{
    /// <summary>Substituted for every route parameter; a well-formed session id shape so
    /// the authentication outcome is observed before any handler-side validation.</summary>
    private const string ParameterPlaceholder = "00000000000000000000000000000000";

    private sealed class PageSurface(string url) : IFrontendPluginSurface
    {
        public bool Approved { get; set; } = true;
        public FrontendPluginSsrFragment? Fragment { get; set; }
        public FrontendPluginActorResult ActorResult { get; set; } = new("void", null);
        public FrontendPluginGateway? GetHttpGateway() => null;
        public IReadOnlyList<FrontendPluginSurfaceEntry> GetPluginSurfaces(string? workspaceRoot) =>
            [new("demo", "Demo", Approved ? "Approved" : "PendingApproval", null, null, url)];
        public Task<FrontendPluginSsrFragment?> GetSsrFragmentAsync(
            string pluginId,
            string fragmentName,
            string? workspaceRoot,
            CancellationToken cancellationToken) =>
            Task.FromResult(pluginId == "demo" && Fragment?.Name == fragmentName ? Fragment : null);
        public Task<FrontendPluginSsrFragmentGrant?> AcquireSsrFragmentGrantAsync(
            string pluginId,
            string fragmentName,
            string? workspaceRoot,
            CancellationToken cancellationToken) =>
            Task.FromResult(pluginId == "demo" && Fragment?.Name == fragmentName && Fragment is { } fragment
                ? new FrontendPluginSsrFragmentGrant("test-grant", fragment.Source, "test-render")
                : null);
        public Task<FrontendPluginActorResult> InvokePluginActorAsync(
            string grantToken,
            string renderId,
            string routePluginId,
            string specifier,
            string actor,
            string method,
            int argumentCount,
            byte[] argumentsGraph,
            string? workspaceRoot,
            CancellationToken cancellationToken)
        {
            if (grantToken != "test-grant" || renderId != "test-render" || routePluginId != "demo")
                throw new FrontendFailureException("actor_grant_invalid", "Actor access grant is unavailable.");
            return Task.FromResult(ActorResult);
        }
        public ValueTask PublishUiFormAsync(string pluginId, string? workspaceRoot, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }

    private static ByteArrayContent ActorCallContent()
    {
        var body = ActorWireProtocol.Encode(
            new ActorWireHeader(
                ActorWireProtocol.Version,
                Type: ActorWireProtocol.CallType,
                Specifier: "@acme/demo",
                Actor: "ui",
                Method: "double",
                ArgumentCount: 1),
            [1, 2, 3]);
        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(ActorWireProtocol.CallContentType);
        return content;
    }

    [Fact(Timeout = 60_000)]
    public async Task PluginSsrFragmentRouteRequiresAuthenticationAndServesDeclaredSource()
    {
        var surface = new PageSurface("http://127.0.0.1:1/")
        {
            Fragment = new FrontendPluginSsrFragment("card", "export default 1;"),
        };
        await using var fixture = await FrontendFixture.StartAsync(TestContext.Current.CancellationToken, surface);
        using var client = fixture.Client;
        using var anonymous = await client.GetAsync("/v1/plugins/demo/ssr-fragments/card", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Token);
        using var response = await client.GetAsync(
            "/v1/plugins/demo/ssr-fragments/card",
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("export default 1;", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
    }

    [Fact(Timeout = 60_000)]
    public async Task PluginActorRouteReturnsTheHostInvocationValue()
    {
        var surface = new PageSurface("http://127.0.0.1:1/")
        {
            ActorResult = new FrontendPluginActorResult("value", [1, 2, 3]),
        };
        await using var fixture = await FrontendFixture.StartAsync(TestContext.Current.CancellationToken, surface);
        using var client = fixture.Client;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Token);
        client.DefaultRequestHeaders.Add(PluginFragmentRenderer.ActorGrantHeader, "test-grant");
        client.DefaultRequestHeaders.Add(PluginFragmentRenderer.ActorRenderHeader, "test-render");
        using var content = ActorCallContent();
        using var response = await client.PostAsync(
            "/v1/plugins/demo/actor-calls", content, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(ActorWireProtocol.TryDecode(
            await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken),
            out var resultHeader,
            out var resultPayload));
        Assert.Equal(ActorWireProtocol.ResultType, resultHeader?.Type);
        Assert.Equal("value", resultHeader?.Kind);
        Assert.Equal(new byte[] { 1, 2, 3 }, resultPayload);
    }

    [Fact(Timeout = 60_000)]
    public async Task PluginActorRouteRejectsTheLegacyJsonCallBody()
    {
        await using var fixture = await FrontendFixture.StartAsync(
            TestContext.Current.CancellationToken,
            new PageSurface("http://127.0.0.1:1/") { ActorResult = new("value", [1]) });
        using var client = fixture.Client;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Token);
        client.DefaultRequestHeaders.Add(PluginFragmentRenderer.ActorGrantHeader, "test-grant");
        client.DefaultRequestHeaders.Add(PluginFragmentRenderer.ActorRenderHeader, "test-render");
        using var content = JsonContent.Create(new
        {
            specifier = "@acme/demo",
            actor = "ui",
            method = "double",
            args = new[] { 21 },
        });
        using var response = await client.PostAsync(
            "/v1/plugins/demo/actor-calls", content, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(
            "invalid_request",
            (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("code").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task PluginActorRouteRequiresAFragmentGrant()
    {
        await using var fixture = await FrontendFixture.StartAsync(
            TestContext.Current.CancellationToken,
            new PageSurface("http://127.0.0.1:1/") { ActorResult = new("value", [1]) });
        using var client = fixture.Client;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Token);
        using var content = ActorCallContent();
        using var response = await client.PostAsync(
            "/v1/plugins/demo/actor-calls", content, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(
            "actor_grant_required",
            (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("code").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task PluginActorRouteRejectsAGrantFromAnotherRender()
    {
        await using var fixture = await FrontendFixture.StartAsync(
            TestContext.Current.CancellationToken,
            new PageSurface("http://127.0.0.1:1/") { ActorResult = new("value", [1]) });
        using var client = fixture.Client;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Token);
        client.DefaultRequestHeaders.Add(PluginFragmentRenderer.ActorGrantHeader, "test-grant");
        client.DefaultRequestHeaders.Add(PluginFragmentRenderer.ActorRenderHeader, "other-render");
        using var content = ActorCallContent();
        using var response = await client.PostAsync(
            "/v1/plugins/demo/actor-calls", content, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(
            "actor_grant_invalid",
            (await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("code").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task PluginPageGrantProxiesOnlyItsOwnMountWithoutCredentials()
    {
        var token = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0));
        await using var upstream = builder.Build();
        upstream.MapPost("/private/plugins/demo/items", async context =>
        {
            if (context.Request.Headers.ContainsKey("Authorization") || context.Request.Headers.ContainsKey("Cookie"))
            {
                context.Response.StatusCode = 403;
                return;
            }
            context.Response.Headers.SetCookie = "unsafe=true";
            await context.Request.Body.CopyToAsync(context.Response.Body, context.RequestAborted);
        });
        upstream.MapGet("/private/plugins/demo/items", () => Results.Text("item"));
        upstream.MapGet("/private/plugins/demo/redirect", () => Results.Redirect("/elsewhere"));
        await upstream.StartAsync(token);
        var plugins = new PageSurface(Assert.Single(upstream.Urls) + "/private/plugins/demo/");
        await using var fixture = await FrontendFixture.StartAsync(token, plugins);
        using var client = fixture.Client;
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Token);
        var index = await client.GetFromJsonAsync<JsonElement>("/v1/plugins", token);
        var path = index.GetProperty("plugins")[0].GetProperty("pageUrl").GetString();
        Assert.NotNull(path);
        Assert.DoesNotContain("private", path);
        Assert.StartsWith("/plugin-ui/demo/", path);
        const string apiPath = "/v1/plugins/demo/ui/items";
        client.DefaultRequestHeaders.Add("Cookie", "test=true");
        using var upload = new StringContent("payload");
        using var response = await client.PostAsync(apiPath, upload, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("payload", await response.Content.ReadAsStringAsync(token));
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        client.DefaultRequestHeaders.Add("Origin", "null");
        using var opaqueWrite = await client.PostAsync(apiPath, null, token);
        Assert.Equal(HttpStatusCode.Forbidden, opaqueWrite.StatusCode);
        client.DefaultRequestHeaders.Authorization = null;
        using var read = await client.GetAsync(path + "items", token);
        Assert.Equal("item", await read.Content.ReadAsStringAsync(token));
        Assert.Equal("null", Assert.Single(read.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("GET, HEAD", string.Join(", ", read.Headers.GetValues("Access-Control-Allow-Methods")));
        Assert.Contains("sandbox allow-scripts", Assert.Single(read.Headers.GetValues("Content-Security-Policy")));
        foreach (var method in new[] { "POST", "PUT", "PATCH", "DELETE", "OPTIONS" })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path + "items");
            using var denied = await client.SendAsync(request, token);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, denied.StatusCode);
            Assert.False(denied.Headers.Contains("Access-Control-Allow-Origin"));
        }
        client.DefaultRequestHeaders.Remove("Origin");
        using var anonymousWrite = await client.PostAsync(apiPath, null, token);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousWrite.StatusCode);
        using var redirect = await client.GetAsync(path + "redirect", token);
        Assert.Equal(HttpStatusCode.BadGateway, redirect.StatusCode);
        plugins.Approved = false;
        using var revoked = await client.GetAsync(path + "redirect", token);
        Assert.Equal(HttpStatusCode.Unauthorized, revoked.StatusCode);
    }

    [Fact(Timeout = 60_000)]
    public async Task EveryRegisteredFrontendEndpointRequiresAuthentication()
    {
        await using var fixture = await FrontendFixture.StartAsync(TestContext.Current.CancellationToken);

        var endpoints = fixture.EnumerateRouteEndpoints();
        Assert.NotEmpty(endpoints);

        // The routes this review found unauthenticated must stay in the table, so a
        // fixture regression cannot quietly vacate the probe loop below.
        var routeTexts = endpoints
            .Select(static endpoint => endpoint.RoutePattern.RawText ?? string.Empty)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var route in new[]
                 {
                     "/v1/skills",
                     "/v1/prompts",
                     "/v1/plugins",
                     "/v1/plugins/{pluginId}/form",
                     "/v1/agent/session",
                     "/v1/agent/sessions/{sessionId}/events",
                     "/attachment-upload",
                 })
        {
            Assert.Contains(route, routeTexts);
        }

        // The attachment upload route is bearer-free by design: its handler requires a
        // VS Code Webview Origin and a single-use upload grant. A bare probe must still fail.
        var capabilityRoutes = new HashSet<string>(StringComparer.Ordinal) { "/attachment-upload" };
        var unexpected = new List<string>();
        foreach (var endpoint in endpoints)
        {
            var rawText = endpoint.RoutePattern.RawText ?? string.Empty;
            if (endpoint.Metadata.GetMetadata<IHttpMethodMetadata>() is not { } methodMetadata)
            {
                throw new InvalidOperationException($"Route '{rawText}' carries no HTTP method metadata.");
            }

            Assert.NotEmpty(methodMetadata.HttpMethods);
            foreach (var httpMethod in methodMetadata.HttpMethods)
            {
                var probePath = BuildProbePath(rawText);
                using var request = new HttpRequestMessage(new HttpMethod(httpMethod), probePath);
                using var response = await fixture.Client.SendAsync(
                    request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
                var expected = capabilityRoutes.Contains(rawText)
                    ? HttpStatusCode.Forbidden
                    : HttpStatusCode.Unauthorized;
                if (response.StatusCode != expected)
                {
                    unexpected.Add($"{httpMethod} {probePath} -> {(int)response.StatusCode}, expected {(int)expected}");
                }
            }
        }

        Assert.Empty(unexpected);
    }

    [Fact(Timeout = 60_000)]
    public async Task CaseVariantPathsAreAuthenticatedLikeTheirCanonicalRoutes()
    {
        await using var fixture = await FrontendFixture.StartAsync(TestContext.Current.CancellationToken);

        var paths = new[] { "/V1/agent/session", "/v1/Agent/session", "/V1/SKILLS" };

        var bypassed = new List<string>();
        foreach (var path in paths)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            using var response = await fixture.Client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
            if (response.StatusCode != HttpStatusCode.Unauthorized)
            {
                bypassed.Add($"GET {path} -> {(int)response.StatusCode}");
            }
        }

        Assert.Empty(bypassed);

        // The same variants are served with a valid token: the 401s above come from the
        // authentication gate, not from endpoint routing failing to match the path.
        foreach (var path in paths)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", fixture.Token);
            using var response = await fixture.Client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
            Assert.True(
                response.IsSuccessStatusCode,
                $"GET {path} with a valid token answered {(int)response.StatusCode}.");
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task EventsWebSocketAcceptsTheTokenAsAQueryParameter()
    {
        await using var fixture = await FrontendFixture.StartAsync(TestContext.Current.CancellationToken);
        var sessionId = await fixture.CreateForegroundSessionAsync(TestContext.Current.CancellationToken);

        // The browser-standard WebSocket client API cannot set headers: the events route
        // must keep accepting the token from the query string, with no Authorization header.
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(
            new Uri($"ws://127.0.0.1:{fixture.Port}/v1/agent/sessions/{sessionId}/events?token={fixture.Token}"),
            TestContext.Current.CancellationToken);
        Assert.Equal("hello", await ReceiveTextFrameTypeAsync(socket, TestContext.Current.CancellationToken));

        // And the same route still rejects a fully anonymous connect.
        using var anonymous = new ClientWebSocket();
        await Assert.ThrowsAnyAsync<WebSocketException>(() => anonymous.ConnectAsync(
            new Uri($"ws://127.0.0.1:{fixture.Port}/v1/agent/sessions/{sessionId}/events"),
            TestContext.Current.CancellationToken));
    }

    /// <summary>Replaces every route parameter with the placeholder; authentication runs
    /// before handler binding, so the substitution only needs to route.</summary>
    private static string BuildProbePath(string? rawText)
    {
        if (rawText is null)
        {
            throw new InvalidOperationException("A frontend route carries no raw pattern text.");
        }

        var segments = rawText.Split('/');
        for (var index = 0; index < segments.Length; index++)
        {
            if (segments[index].StartsWith('{') && segments[index].EndsWith('}'))
            {
                segments[index] = ParameterPlaceholder;
            }
        }

        return "/" + string.Join('/', segments.Where(static segment => segment.Length > 0));
    }

    private static async Task<string> ReceiveTextFrameTypeAsync(WebSocket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        using var message = new MemoryStream();
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellationToken);
            message.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);

        Assert.Equal(WebSocketMessageType.Text, result.MessageType);
        using var document = JsonDocument.Parse(message.ToArray());
        return document.RootElement.GetProperty("type").GetString()
               ?? throw new InvalidOperationException("The events frame carried no type.");
    }

    /// <summary>A bare <c>WebApplication</c> hosting the real frontend endpoint table with
    /// the product token options, an in-memory session graph, and no control plane: the
    /// registered routes are exactly the frontend API surface under test.</summary>
    private sealed class FrontendFixture : IAsyncDisposable
    {
        private readonly WebApplication _application;
        private readonly FrontendOptions _options;
        private readonly FrontendHost _host;
        private readonly MaieuticsAgentSessionManager _manager;
        private readonly HttpClient _client;

        private FrontendFixture(
            WebApplication application,
            FrontendOptions options,
            FrontendHost host,
            MaieuticsAgentSessionManager manager)
        {
            _application = application;
            _options = options;
            _host = host;
            _manager = manager;
            // No default Authorization header: the anonymous probes must reach the
            // gate without a token, so callers attach credentials per request.
            _client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{options.Port}") };
        }

        public HttpClient Client => _client;

        public string Token => _options.Token;

        public int Port => _options.Port;

        public IReadOnlyList<RouteEndpoint> EnumerateRouteEndpoints() =>
            ((IEndpointRouteBuilder)_application).DataSources
            .SelectMany(static source => source.Endpoints)
            .OfType<RouteEndpoint>()
            .ToArray();

        public async Task<string> CreateForegroundSessionAsync(CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/agent/session");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _options.Token);
            using var response = await _client.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            Assert.True(
                response.IsSuccessStatusCode,
                $"The foreground session could not be described: {(int)response.StatusCode}.");
            var session = await response.Content.ReadFromJsonAsync(
                              FrontendSessionJsonContext.Default.FrontendSessionInfo, cancellationToken)
                          ?? throw new InvalidOperationException("The session description body was empty.");
            return session.Id;
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _host.DisposeAsync();
            await _manager.DisposeAsync();
            try
            {
                await _application.StopAsync(cleanup.Token);
            }
            finally
            {
                await _application.DisposeAsync();
            }
        }

        public static async Task<FrontendFixture> StartAsync(CancellationToken cancellationToken, IFrontendPluginSurface? plugins = null)
        {
            // FrontendOptions.Create reserves the loopback port Kestrel binds below, the
            // same arrangement the executable's composition root uses; the discovery file
            // is only a token carrier here and is never written.
            var options = FrontendOptions.Create(Path.Combine(
                Path.GetTempPath(), $"maieutics-frontend-route-auth-{Guid.NewGuid():N}.json"));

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

            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, options.Port));
            var application = builder.Build();
            var host = FrontendHost.CreateForTesting(
                options, service, turnQueue, NullLogger<FrontendHost>.Instance, pluginSurface: plugins);
            host.MapEndpoints(application);
            if (plugins is not null) new BrowserFrontend(options, TimeProvider.System, TestApplicationPaths.BundledAssets).MapEndpoints(application);
            application.UseWebSockets();
            await application.StartAsync(cancellationToken);
            return new FrontendFixture(application, options, host, manager);
        }
    }
}

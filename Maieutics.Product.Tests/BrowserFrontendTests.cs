using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Maieutics.Frontend;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class BrowserFrontendTests
{
    [Fact]
    public void BrowserBootstrapUsesTheVersionedDiscoveryShapeAndToleratesUnknownFields()
    {
        using var stream = typeof(BrowserFrontendTests).Assembly.GetManifestResourceStream(
            "Maieutics.Product.Tests.Fixtures.browser-bootstrap-v1.json")
            ?? throw new InvalidOperationException("Missing browser fixture.");
        using var fixture = JsonDocument.Parse(stream);
        var request = JsonSerializer.Deserialize(fixture.RootElement.GetProperty("request").GetRawText(),
            BrowserJsonContext.Default.BrowserGrant);
        Assert.NotNull(request);
        Assert.Equal(1, request.Version);
        Assert.Equal(new string('a', 64), request.Grant);
        var response = new BrowserAuthorization(1, "http://127.0.0.1:12345", new string('b', 64), 123);
        using var serialized = JsonDocument.Parse(JsonSerializer.Serialize(response, BrowserJsonContext.Default.BrowserAuthorization));
        Assert.True(JsonElement.DeepEquals(fixture.RootElement.GetProperty("response"), serialized.RootElement),
            "Browser bootstrap must retain the provider-neutral discovery v1 shape.");
    }

    [Fact]
    public void SessionProfileMetadataIsAdditiveAndToleratesUnknownFields()
    {
        using var stream = typeof(BrowserFrontendTests).Assembly.GetManifestResourceStream(
            "Maieutics.Product.Tests.Fixtures.session-metadata-v1.json")
            ?? throw new InvalidOperationException("Missing session metadata fixture.");
        using var fixture = JsonDocument.Parse(stream);
        var older = JsonSerializer.Deserialize(fixture.RootElement.GetProperty("old").GetRawText(),
            FrontendSessionJsonContext.Default.FrontendSessionInfo);
        var current = JsonSerializer.Deserialize(fixture.RootElement.GetProperty("current").GetRawText(),
            FrontendSessionJsonContext.Default.FrontendSessionInfo);
        Assert.NotNull(older);
        Assert.Null(older.ProfileId);
        Assert.NotNull(current);
        Assert.Equal("session-profile", current.ProfileId);
        using var encoded = JsonDocument.Parse(JsonSerializer.Serialize(current, FrontendSessionJsonContext.Default.FrontendSessionInfo));
        Assert.Equal("session-profile", encoded.RootElement.GetProperty("profileId").GetString());
        Assert.False(encoded.RootElement.TryGetProperty("futureField", out _));
    }

    [Fact(Timeout = 60_000)]
    public async Task ExpiredAndConcurrentBootstrapGrantsHaveOneBoundedSettlement()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        var clock = new FakeTimeProvider();
        await using var harness = await FrontendApiIntegrationTests.FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted), hanging: false,
            configureBuilder: builder => builder.Services.AddSingleton(services =>
                new BrowserFrontend(services.GetRequiredService<FrontendOptions>(), clock, services.GetRequiredService<IBundledAssets>())),
            transformConfiguration: text =>
            {
                var node = JsonNode.Parse(text) ?? throw new InvalidOperationException("Missing configuration.");
                var options = node["Maieutics"] ?? throw new InvalidOperationException("Missing options.");
                options["Frontend"] = new JsonObject { ["Browser"] = true };
                return node.ToJsonString();
            });
        using var client = new HttpClient();
        client.BaseAddress = new Uri(harness.Url);
        client.DefaultRequestHeaders.Add("Origin", harness.Url);
        var expired = new Uri(harness.Browser.IssueLaunchLink()).Fragment["#grant=".Length..];
        clock.Advance(TimeSpan.FromMinutes(6));
        using (var response = await client.PostAsJsonAsync("/ui/bootstrap", new { version = 1, grant = expired }, budget.Token))
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var grant = new Uri(harness.Browser.IssueLaunchLink()).Fragment["#grant=".Length..];
        var replies = await Task.WhenAll(
            client.PostAsJsonAsync("/ui/bootstrap", new { version = 1, grant }, budget.Token),
            client.PostAsJsonAsync("/ui/bootstrap", new { version = 1, grant }, budget.Token));
        try
        {
            Assert.Single(replies, reply => reply.StatusCode == HttpStatusCode.OK);
            Assert.Single(replies, reply => reply.StatusCode == HttpStatusCode.Unauthorized);
        }
        finally { foreach (var reply in replies) reply.Dispose(); }
        using var oversized = new StringContent(new string('x', 1025), Encoding.UTF8, "application/json");
        using var tooLarge = await client.PostAsync("/ui/bootstrap", oversized, budget.Token);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
    }

    [Fact(Timeout = 60_000)]
    public async Task BundledBrowserAssetsAndSingleUseAuthorizationKeepTheApiGateIntact()
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(45));
        await using var harness = await FrontendApiIntegrationTests.FrontendHarness.StartAsync(budget.Token,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "browser answer"),
            hanging: false, transformConfiguration: text =>
            {
                var node = JsonNode.Parse(text) ?? throw new InvalidOperationException("Missing test configuration.");
                var options = node["Maieutics"] ?? throw new InvalidOperationException("Missing options.");
                options["Frontend"] = new JsonObject { ["Browser"] = true };
                return node.ToJsonString();
            });
        using var client = new HttpClient();
        client.BaseAddress = new Uri(harness.Url);
        foreach (var path in new[] { "/ui/", "/ui/app.js", "/ui/styles.css", "/ui/conversation.css", "/ui/output.css", "/ui/sessions/example" })
        {
            using var asset = await client.GetAsync(path, budget.Token);
            Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
            Assert.Equal("no-store", asset.Headers.CacheControl?.ToString());
            Assert.Contains("script-src 'self'", Assert.Single(asset.Headers.GetValues("Content-Security-Policy")));
            var content = await asset.Content.ReadAsByteArrayAsync(budget.Token);
            Assert.NotEmpty(content);
            Assert.DoesNotContain(harness.Token, Encoding.UTF8.GetString(content));
        }
        using var testEntry = await client.GetAsync("/ui/components.js", budget.Token);
        Assert.Equal(HttpStatusCode.NotFound, testEntry.StatusCode);
        var html = await client.GetStringAsync("/ui/", budget.Token);
        var versioned = Assert.Single(html.Split('"'), part => part.StartsWith("/ui/app.js?v=", StringComparison.Ordinal));
        using (var rejected = new HttpRequestMessage(HttpMethod.Get, versioned))
        {
            rejected.Headers.AcceptEncoding.ParseAdd("gzip;q=0, identity;q=0");
            using var response = await client.SendAsync(rejected, budget.Token);
            Assert.Equal(HttpStatusCode.NotAcceptable, response.StatusCode);
            Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, versioned))
        {
            request.Headers.AcceptEncoding.ParseAdd("gzip");
            using var zipped = await client.SendAsync(request, budget.Token);
            Assert.Contains("gzip", zipped.Content.Headers.ContentEncoding);
            Assert.Contains("Accept-Encoding", zipped.Headers.Vary);
            Assert.Contains("immutable", zipped.Headers.CacheControl?.ToString());
            await using var gzip = new System.IO.Compression.GZipStream(
                await zipped.Content.ReadAsStreamAsync(budget.Token), System.IO.Compression.CompressionMode.Decompress);
            using var bytes = new MemoryStream();
            await gzip.CopyToAsync(bytes, budget.Token);
            Assert.Equal(await client.GetByteArrayAsync("/ui/app.js", budget.Token), bytes.ToArray());
        }
        using (var request = new HttpRequestMessage(HttpMethod.Get, versioned + "bad"))
        {
            request.Headers.AcceptEncoding.ParseAdd("gzip;q=0, *;q=1");
            using var plain = await client.SendAsync(request, budget.Token);
            Assert.Empty(plain.Content.Headers.ContentEncoding);
            Assert.Equal("no-store", plain.Headers.CacheControl?.ToString());
        }
        using (var worker = await client.GetAsync("/ui/component-worker.js", budget.Token))
        {
            Assert.Equal(HttpStatusCode.OK, worker.StatusCode);
            var policy = Assert.Single(worker.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("script-src blob:", policy);
            Assert.Contains("connect-src 'none'", policy);
            Assert.Contains("worker-src 'none'", policy);
            Assert.DoesNotContain("'self'", policy);
        }
        using (var page = await client.GetAsync("/ui/", budget.Token))
        {
            var policy = Assert.Single(page.Headers.GetValues("Content-Security-Policy"));
            Assert.Contains("worker-src 'self'", policy);
            Assert.Contains($"frame-src {harness.Url}/plugin-ui/", policy);
            Assert.Contains("frame-ancestors 'none'", policy);
            Assert.DoesNotContain("'unsafe-eval'", policy);
        }
        using (var denied = await client.GetAsync("/v1/agent/capabilities", budget.Token))
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        var link = new Uri(harness.Browser.IssueLaunchLink());
        var grant = link.Fragment["#grant=".Length..];
        using (var wrongOrigin = new HttpRequestMessage(HttpMethod.Post, "/ui/bootstrap"))
        {
            wrongOrigin.Headers.Add("Origin", "https://other.example");
            wrongOrigin.Content = JsonContent.Create(new { version = 1, grant });
            using var denied = await client.SendAsync(wrongOrigin, budget.Token);
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        }
        client.DefaultRequestHeaders.Add("Origin", harness.Url);
        using (var authorized = await client.PostAsJsonAsync("/ui/bootstrap", new { version = 1, grant }, budget.Token))
        {
            Assert.Equal(HttpStatusCode.OK, authorized.StatusCode);
            var body = await authorized.Content.ReadFromJsonAsync<JsonElement>(budget.Token);
            Assert.Equal(harness.Token, body.GetProperty("token").GetString());
            Assert.Equal(harness.Url, body.GetProperty("url").GetString());
        }
        using (var replay = await client.PostAsJsonAsync("/ui/bootstrap", new { version = 1, grant }, budget.Token))
            Assert.Equal(HttpStatusCode.Unauthorized, replay.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", harness.Token);
        using (var valid = await client.GetAsync("/v1/agent/capabilities", budget.Token))
            Assert.Equal(HttpStatusCode.OK, valid.StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Add("Origin", "null");
        using (var crossOrigin = await client.GetAsync("/v1/agent/capabilities", budget.Token))
            Assert.Equal(HttpStatusCode.Forbidden, crossOrigin.StatusCode);
        client.DefaultRequestHeaders.Remove("Origin");
        client.DefaultRequestHeaders.Host = "other.example";
        using (var rebinding = await client.GetAsync("/ui/", budget.Token))
            Assert.Equal(HttpStatusCode.Forbidden, rebinding.StatusCode);
    }
}

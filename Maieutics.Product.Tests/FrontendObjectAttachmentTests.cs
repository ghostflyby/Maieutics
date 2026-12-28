using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Maieutics.Product.Tests;

/// <summary>
///     The attachment flow end to end (docs/contracts/web-frontend-protocol.md, "Attachments"): the
///     upload endpoint publishes bytes into the object store and answers the content address,
///     the turn build path parses canonical markers into blob reference data parts, and a
///     committed marker reference keeps its object alive across <c>%session gc</c>-style
///     pruning.
/// </summary>
[Collection(ProductIntegrationCollection.Name)]
public sealed class FrontendObjectAttachmentTests
{
    [Fact(Timeout = 60_000)]
    public async Task ScopedUploadsRequireOneUseGrantsAndHonorViewRevocation()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(50));
        var token = deadline.Token;
        await using var harness = await StartPersistenceHostAsync(token);
        using var client = harness.CreateClient();

        var session = await harness.GetSessionIdAsync(token);
        var path = $"/v1/agent/sessions/{session}/uploads/{Guid.NewGuid():N}";
        using var browser = harness.CreateClient();
        browser.DefaultRequestHeaders.Authorization = null;
        using var denied = await browser.PostAsync(path, null, token);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);

        static async Task<string> Issue(HttpClient client, string address, CancellationToken token)
        {
            using var response = await client.PostAsync(address, null, token);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsStringAsync(token);
        }

        static async Task<HttpStatusCode> Send(
            HttpClient browser,
            string grant,
            CancellationToken token,
            string origin = "vscode-webview://test")
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/attachment-upload");
            request.Headers.Add("Origin", origin);
            request.Headers.Add("X-Maieutics-Upload", grant);
            request.Content = new ChunkedContent([[0, 255], [7]]);
            request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            using var response = await browser.SendAsync(request, token);
            return response.StatusCode;
        }

        using var preflight = new HttpRequestMessage(HttpMethod.Options, "/attachment-upload");
        preflight.Headers.Add("Origin", "https://test.vscode-cdn.net");
        using var allowed = await browser.SendAsync(preflight, token);
        Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);
        Assert.Equal("https://test.vscode-cdn.net", Assert.Single(allowed.Headers.GetValues("Access-Control-Allow-Origin")));
        var cancelledPath = $"{path}?attempt={Guid.NewGuid():D}";
        var cancelled = await Issue(client, cancelledPath, token);
        var grant = await Issue(client, $"{path}?attempt={Guid.NewGuid():D}", token);
        using var cancelledResponse = await client.DeleteAsync(cancelledPath, token);
        Assert.Equal(HttpStatusCode.NoContent, cancelledResponse.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await Send(browser, cancelled, token));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(browser, grant, token, "null"));
        var race = await Task.WhenAll(
            Send(browser, grant, token),
            Send(browser, grant, token));
        Assert.Single(race, status => status == HttpStatusCode.OK);
        Assert.Single(race, status => status == HttpStatusCode.Forbidden);
        harness.SessionService.MaxIngestBytes = 2;
        var oversized = await Issue(client, path, token);
        Assert.Equal(HttpStatusCode.BadRequest, await Send(browser, oversized, token));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(browser, oversized, token));
        Assert.Equal(HttpStatusCode.Forbidden, await Send(browser, grant, token));
        var unused = await Issue(client, path, token);
        using var revoked = await client.DeleteAsync(path, token);
        Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await Send(browser, unused, token));
    }

    [Fact(Timeout = 60_000)]
    public async Task UploadAnswersContentAddressAndServesTheBytesBack()
    {
        await using var harness = await StartPersistenceHostAsync(TestContext.Current.CancellationToken);
        var client = harness.Client;
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        var payload = "attachment bytes"u8.ToArray();
        var response = await client.PostAsync(
            $"/v1/agent/sessions/{sessionId}/objects?name=shot.png",
            new ByteArrayContent(payload),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var uploaded = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        var sha256 = uploaded.GetProperty("sha256").GetString();
        Assert.Matches("^[0-9a-f]{64}$", sha256);
        Assert.Equal(payload.Length, uploaded.GetProperty("byteLength").GetInt64());

        // The content address is the same object store the display-bundle GET serves.
        var served = await client.GetAsync($"/v1/objects/{sha256}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal(payload, await served.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));

        // Content addressing: identical bytes deduplicate to the same address.
        var again = await client.PostAsync(
            $"/v1/agent/sessions/{sessionId}/objects",
            new ByteArrayContent(payload),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(sha256, (await again.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("sha256").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task UploadRejectsUnknownSessionAndOversizedPayloadTyped()
    {
        await using var harness = await StartPersistenceHostAsync(TestContext.Current.CancellationToken);
        var client = harness.Client;

        var unknown = await client.PostAsync(
            $"/v1/agent/sessions/{new string('e', 32)}/objects",
            new ByteArrayContent([1, 2, 3]),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal("not_found", (await unknown.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("code").GetString());

        // The ingest bound is a typed 400, not a transport-level abort; the declared
        // Content-Length alone is enough to reject before the body is read.
        harness.SessionService.MaxIngestBytes = 8;
        var oversized = await client.PostAsync(
            "/v1/agent/sessions/anything/objects",
            new ByteArrayContent(new byte[9]),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, oversized.StatusCode);
        Assert.Equal("invalid_request", (await oversized.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("code").GetString());

        // Chunked uploads without Content-Length stream directly to disk and fail typed mid-stream.
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);
        using var chunkedValid = new ChunkedContent([[1, 2, 3], [4, 5]]);
        var validResponse = await client.PostAsync(
            $"/v1/agent/sessions/{sessionId}/objects",
            chunkedValid,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, validResponse.StatusCode);
        var uploaded = await validResponse.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(5, uploaded.GetProperty("byteLength").GetInt64());

        using var chunkedOversized = new ChunkedContent([[1, 2, 3, 4], [5, 6, 7, 8, 9]]);
        var chunkedRejected = await client.PostAsync(
            $"/v1/agent/sessions/{sessionId}/objects",
            chunkedOversized,
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, chunkedRejected.StatusCode);
        Assert.Equal("invalid_request", (await chunkedRejected.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("code").GetString());
    }

    private sealed class ChunkedContent(byte[][] chunks) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            foreach (var chunk in chunks)
            {
                await stream.WriteAsync(chunk).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = -1;
            return false;
        }
    }

    [Fact(Timeout = 60_000)]
    public async Task MarkerTurnCommitsTheTextPartAndOneBlobDataPartPerMarker()
    {
        await using var harness = await StartPersistenceHostAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        var first = harness.ObjectStore.Ingest(new MemoryStream([1, 2, 3]));
        var second = harness.ObjectStore.Ingest(new MemoryStream([9, 8, 7, 6]));
        // The third marker's display name carries the grammar's quote/backslash escapes;
        // the server must reverse them exactly like the extension does.
        var text = $"Look\n[[maieutics:object sha256={first.Sha256} mime=image/png name=\"shot.png\"]]\n"
                   + $"[[maieutics:object sha256={second.Sha256} mime=image/jpeg name=\"my \\\"shot\\\"\\\\v1.jpg\"]]";

        await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
        await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
        await harness.SubmitTurnAsync(sessionId, text, TestContext.Current.CancellationToken);
        await events.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "run.status" &&
                     frame.GetProperty("state").GetString() == "idle",
            TestContext.Current.CancellationToken);

        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", TestContext.Current.CancellationToken);
        var user = transcript
            .GetProperty("turns")[0]
            .GetProperty("messages")[0];
        Assert.Equal("user", user.GetProperty("role").GetString());
        var parts = user.GetProperty("parts");
        Assert.Equal(3, parts.GetArrayLength());

        Assert.Equal("text", parts[0].GetProperty("kind").GetString());
        Assert.Equal("Look\n\n", parts[0].GetProperty("text").GetString());

        Assert.Equal("data", parts[1].GetProperty("kind").GetString());
        var firstValue = parts[1].GetProperty("value");
        Assert.Equal(first.Sha256, firstValue.GetProperty("sha256").GetString());
        Assert.Equal(3, firstValue.GetProperty("size").GetInt64());
        Assert.Equal("image/png", firstValue.GetProperty("mediaType").GetString());
        Assert.Equal("shot.png", firstValue.GetProperty("name").GetString());

        Assert.Equal("data", parts[2].GetProperty("kind").GetString());
        var secondValue = parts[2].GetProperty("value");
        Assert.Equal(second.Sha256, secondValue.GetProperty("sha256").GetString());
        Assert.Equal("image/jpeg", secondValue.GetProperty("mediaType").GetString());
        Assert.Equal("my \"shot\"\\v1.jpg", secondValue.GetProperty("name").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task MarkerWhoseObjectIsMissingFailsTheSubmissionTyped()
    {
        await using var harness = await StartPersistenceHostAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        var missing = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/turns",
            new { text = $"[[maieutics:object sha256={new string('a', 64)} mime=image/png name=\"gone.png\"]]" },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal("not_found", (await missing.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken))
            .GetProperty("code").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task NonCanonicalLookalikeStaysLiteralText()
    {
        await using var harness = await StartPersistenceHostAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        // Uppercase hex breaks the canonical grammar, so the whole line is ordinary text:
        // a user-written look-alike can never become a reference.
        var lookalike = $"[[maieutics:object sha256={new string('A', 64)} mime=image/png name=\"no.png\"]]";
        await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
        await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
        await harness.SubmitTurnAsync(sessionId, lookalike, TestContext.Current.CancellationToken);
        await events.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "run.status" &&
                     frame.GetProperty("state").GetString() == "idle",
            TestContext.Current.CancellationToken);

        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", TestContext.Current.CancellationToken);
        var parts = transcript.GetProperty("turns")[0].GetProperty("messages")[0].GetProperty("parts");
        Assert.Equal(1, parts.GetArrayLength());
        Assert.Equal("text", parts[0].GetProperty("kind").GetString());
        Assert.Equal(lookalike, parts[0].GetProperty("text").GetString());
    }

    [Fact(Timeout = 60_000)]
    public async Task QueuedMarkerTurnParsesAtDrainAndItsObjectSurvivesPrune()
    {
        await using var harness = await StartPersistenceHostAsync(TestContext.Current.CancellationToken);
        var sessionId = await harness.GetSessionIdAsync(TestContext.Current.CancellationToken);

        var referenced = harness.ObjectStore.Ingest(new MemoryStream([5, 5, 5]));
        var unreferenced = harness.ObjectStore.Ingest(new MemoryStream([6, 6, 6]));
        var text = $"[[maieutics:object sha256={referenced.Sha256} mime=image/png name=\"q.png\"]]";

        await using var events = await harness.OpenEventsAsync(sessionId, TestContext.Current.CancellationToken);
        await events.ReceiveFrameAsync(TestContext.Current.CancellationToken);
        var enqueue = await harness.Client.PostAsJsonAsync(
            $"/v1/agent/sessions/{sessionId}/queue",
            new { items = new[] { new { text } } },
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, enqueue.StatusCode);
        await events.CollectUntilAsync(
            frame => frame.GetProperty("type").GetString() == "run.status" &&
                     frame.GetProperty("state").GetString() == "idle",
            TestContext.Current.CancellationToken);

        var transcript = await harness.Client.GetFromJsonAsync<JsonElement>(
            $"/v1/agent/sessions/{sessionId}/transcript", TestContext.Current.CancellationToken);
        var parts = transcript.GetProperty("turns")[0].GetProperty("messages")[0].GetProperty("parts");
        Assert.Equal(1, parts.GetArrayLength());
        Assert.Equal("data", parts[0].GetProperty("kind").GetString());
        Assert.Equal(referenced.Sha256, parts[0].GetProperty("value").GetProperty("sha256").GetString());

        // The committed marker's blob reference is the object's live set: pruning with no
        // grace removes the unreferenced upload and keeps the referenced one.
        Assert.True(harness.SessionManager.PruneObjects(TimeSpan.Zero) >= 1);
        Assert.True(harness.ObjectStore.Exists(referenced.Sha256));
        Assert.False(harness.ObjectStore.Exists(unreferenced.Sha256));
    }

    private static Task<FrontendApiIntegrationTests.FrontendHarness> StartPersistenceHostAsync(
        CancellationToken cancellationToken)
    {
        // The object store (and the attachment flow) only exists when Agent persistence is
        // enabled; the transform turns it on for this host.
        return FrontendApiIntegrationTests.FrontendHarness.StartAsync(
            cancellationToken,
            new GatedModelProvider(ModelApiFlavor.ChatCompletions, ProviderGateMode.Scripted, answer: "seen"),
            hanging: false,
            transformConfiguration: body => body.Replace(
                "\"Maieutics\": {",
                """
                "Maieutics": {
                    "Agent": { "Persistence": { "Enabled": true } },
                """,
                StringComparison.Ordinal));
    }

}

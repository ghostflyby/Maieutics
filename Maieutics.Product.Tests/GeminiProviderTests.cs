using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Providers;
using Maieutics.Providers.Gemini;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class GeminiProviderTests
{
    [Fact(Timeout = 15_000)]
    public async Task StreamsTextWithSystemInstructionAndApiKey()
    {
        await using var server = new FakeGeminiServer(
            """
            data: {"candidates":[{"content":{"role":"model","parts":[{"text":"Hello"}]}}]}

            """);
        using var client = GeminiChatClientFactory.Create(
            "gemini-test",
            new GeminiSourceOptions("configured-key", server.Endpoint));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           new[]
                           {
                               new ChatMessage(ChatRole.System, "Be brief."),
                               new ChatMessage(ChatRole.User, "Say hello")
                           },
                           new ChatOptions { MaxOutputTokens = 64 },
                           TestContext.Current.CancellationToken))
            updates.Add(update);

        var request = await server.Request.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/v1beta/models/gemini-test:streamGenerateContent?alt=sse", request.Path);
        Assert.Equal("configured-key", request.Headers["x-goog-api-key"]);
        Assert.Equal("Be brief.",
            request.Body.GetProperty("systemInstruction").GetProperty("parts")[0].GetProperty("text").GetString());
        Assert.Equal(64,
            request.Body.GetProperty("generationConfig").GetProperty("maxOutputTokens").GetInt32());
        Assert.Equal("Hello", string.Concat(updates.SelectMany(static update => update.Contents)
            .OfType<TextContent>()
            .Select(static content => content.Text)));
    }

    [Fact(Timeout = 15_000)]
    public async Task MapsFunctionCallsThinkingAndCachedUsage()
    {
        await using var server = new FakeGeminiServer(
            """
            data: {"candidates":[{"content":{"parts":[{"text":"plan","thought":true,"thoughtSignature":"sig-1"}]}}]}

            data: {"candidates":[{"content":{"parts":[{"functionCall":{"name":"echo","args":{"text":"hi"}}}]}}],"usageMetadata":{"promptTokenCount":10,"candidatesTokenCount":4,"totalTokenCount":14,"cachedContentTokenCount":6,"thoughtsTokenCount":2}}

            """);
        using var client = GeminiChatClientFactory.Create(
            "gemini-test",
            new GeminiSourceOptions("configured-key", server.Endpoint));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           "Call echo",
                           cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        await server.Request.WaitAsync(TestContext.Current.CancellationToken);
        var contents = updates.SelectMany(static update => update.Contents).ToArray();
        var call = Assert.Single(contents.OfType<FunctionCallContent>());
        Assert.Equal("echo", call.Name);
        var arguments = Assert.IsAssignableFrom<IReadOnlyDictionary<string, object?>>(call.Arguments);
        Assert.True(arguments.TryGetValue("text", out var textArgument));
        Assert.Equal("hi", JsonSerializer.Serialize(textArgument).Trim('"'));
        var reasoning = Assert.Single(contents.OfType<TextReasoningContent>());
        Assert.Equal("plan", reasoning.Text);
        Assert.Equal("sig-1", reasoning.ProtectedData);
        var usage = Assert.Single(contents.OfType<UsageContent>()).Details;
        Assert.Equal(10, usage.InputTokenCount);
        Assert.Equal(4, usage.OutputTokenCount);
        Assert.Equal(14, usage.TotalTokenCount);
        Assert.Equal(6, usage.CachedInputTokenCount);
        Assert.Equal(2L, usage.ReasoningTokenCount);
        Assert.Equal(2L, AgentTurnUsage.FromDetails(usage)?.ReasoningTokens);
    }

    [Fact(Timeout = 15_000)]
    public async Task SendsInlineImagePdfAndGoogleSearchTool()
    {
        await using var server = new FakeGeminiServer(
            """
            data: {"candidates":[{"content":{"parts":[{"text":"ok"}]},"groundingMetadata":{"webSearchQueries":["example","example"],"groundingChunks":[{"web":{"uri":"https://example.com","title":"Example"}}]}}]}

            """);
        using var client = GeminiChatClientFactory.Create(
            "gemini-test",
            new GeminiSourceOptions("configured-key", server.Endpoint));
        var image = new DataContent(new byte[] { 1, 2, 3 }, "image/png");
        var document = new DataContent(new byte[] { 4, 5, 6 }, "application/pdf");
        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           new[]
                           {
                               new ChatMessage(ChatRole.User,
                                   [image, document, new TextContent("What is this?")])
                           },
                           new ChatOptions { Tools = [new HostedWebSearchTool()] },
                           TestContext.Current.CancellationToken))
            updates.Add(update);

        var request = await server.Request.WaitAsync(TestContext.Current.CancellationToken);
        var parts = request.Body.GetProperty("contents")[0].GetProperty("parts");
        Assert.Equal("image/png", parts[0].GetProperty("inlineData").GetProperty("mimeType").GetString());
        Assert.Equal(Convert.ToBase64String([1, 2, 3]),
            parts[0].GetProperty("inlineData").GetProperty("data").GetString());
        Assert.Equal("application/pdf", parts[1].GetProperty("inlineData").GetProperty("mimeType").GetString());
        Assert.Equal(Convert.ToBase64String([4, 5, 6]),
            parts[1].GetProperty("inlineData").GetProperty("data").GetString());
        var tools = request.Body.GetProperty("tools");
        Assert.Contains(tools.EnumerateArray(), static tool => tool.TryGetProperty("googleSearch", out _));
        var call = Assert.Single(updates.SelectMany(static update => update.Contents)
            .OfType<WebSearchToolCallContent>());
        Assert.Equal(["example"], call.Queries);
        var citation = Assert.Single(updates.SelectMany(static update => update.Contents)
            .OfType<TextContent>()
            .SelectMany(static content => content.Annotations ?? Array.Empty<AIAnnotation>())
            .OfType<CitationAnnotation>());
        Assert.Equal("Example", citation.Title);
        Assert.Equal(new Uri("https://example.com"), citation.Url);
    }

    [Fact(Timeout = 15_000)]
    public async Task SendsThinkingConfigAndCachedContentReference()
    {
        await using var server = new FakeGeminiServer(
            """
            data: {"candidates":[{"content":{"parts":[{"text":"ok"}]}}]}

            """);
        var source = new GeminiSourceOptions("configured-key", server.Endpoint)
        {
            ThinkingBudgetTokens = 1024,
            CachedContent = "cachedContents/abc123"
        };
        using var client = GeminiChatClientFactory.Create("gemini-test", source);
        await foreach (var _ in client.GetStreamingResponseAsync(
                           "hi",
                           cancellationToken: TestContext.Current.CancellationToken))
        {
        }

        var request = await server.Request.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("cachedContents/abc123", request.Body.GetProperty("cachedContent").GetString());
        var thinking = request.Body.GetProperty("generationConfig").GetProperty("thinkingConfig");
        Assert.Equal(1024, thinking.GetProperty("thinkingBudget").GetInt32());
        Assert.True(thinking.GetProperty("includeThoughts").GetBoolean());
    }

    [Fact(Timeout = 15_000)]
    public async Task DiscoversModelsAndReadsGeminiMetadata()
    {
        await using var server = new FakeGeminiServer(
            """
            {"models":[{"name":"models/gemini-pro","displayName":"Gemini Pro","inputTokenLimit":1000000,"outputTokenLimit":8192,"supportedGenerationMethods":["generateContent","countTokens"]}],"nextPageToken":null}
            """,
            contentType: "application/json");
        var factory = new GeminiChatClientFactory();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Source:Provider"] = "Google",
                ["Source:ApiKey"] = "configured-key",
                ["Source:Endpoint"] = server.Endpoint.AbsoluteUri
            })
            .Build();
        var source = Assert.IsAssignableFrom<IModelDiscoverySource>(
            factory.BindSource("gemini", configuration.GetSection("Source")));

        var models = await source.GetAvailableModelsAsync(TestContext.Current.CancellationToken);

        var request = await server.Request.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("GET", request.Method);
        Assert.Equal("/v1beta/models?pageSize=1000", request.Path);
        Assert.Equal("configured-key", request.Headers["x-goog-api-key"]);
        var model = Assert.Single(models);
        Assert.Equal("gemini-pro", model.Id);
        Assert.Equal(1_000_000, model.ContextWindow);
        Assert.Equal(8192, model.MaxOutputTokens);
        Assert.Contains("generateContent", model.GenerationMethods);
    }

    [Fact(Timeout = 15_000)]
    public void CapabilityRegistryTreatsGeminiAsAMultimodalVendor()
    {
        _ = TestContext.Current.CancellationToken;
        var configuration = new ConfigurationBuilder().Build();
        var registry = CapabilityRegistry.Create(configuration);
        var source = new GeminiChatClientFactory().BindSource(
            "gemini",
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Source:Provider"] = "Google",
                    ["Source:ApiKey"] = "configured-key"
                })
                .Build()
                .GetSection("Source"));

        var resolution = registry.Resolve(source, "gemini-test");

        Assert.True(resolution.KnownVendor);
        Assert.Contains("WebSearch", resolution.Effective);
        Assert.Contains("ImageInput", resolution.Effective);
        Assert.Contains("DocumentInput", resolution.Effective);
    }

    [Fact(Timeout = 15_000)]
    public async Task ProviderErrorResponseIsClassified()
    {
        await using var server = new FakeGeminiServer(
            """{"error":{"code":401,"message":"bad key","status":"UNAUTHENTICATED"}}""",
            statusCode: "401 Unauthorized",
            contentType: "application/json");
        using var client = GeminiChatClientFactory.Create(
            "gemini-test",
            new GeminiSourceOptions("bad-key", server.Endpoint));

        var failure = await Assert.ThrowsAsync<AgentProviderException>(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                               "hi",
                               cancellationToken: TestContext.Current.CancellationToken))
            {
            }
        });
        Assert.Equal(AgentProviderFailureKind.Authentication, failure.Kind);
        await server.Request.WaitAsync(TestContext.Current.CancellationToken);
    }

    private sealed class FakeGeminiServer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string _contentType;
        private readonly string _response;
        private readonly string _statusCode;

        public FakeGeminiServer(
            string response,
            string contentType = "text/event-stream",
            string statusCode = "200 OK")
        {
            _response = response;
            _contentType = contentType;
            _statusCode = statusCode;
            _listener.Start();
            var endpoint = (IPEndPoint)_listener.LocalEndpoint;
            Endpoint = new Uri($"http://127.0.0.1:{endpoint.Port}");
            Request = ServeAsync(_cancellation.Token);
        }

        public Uri Endpoint { get; }

        public Task<ObservedRequest> Request { get; }

        public async ValueTask DisposeAsync()
        {
            await _cancellation.CancelAsync();
            _listener.Stop();
            try
            {
                await Request.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_cancellation.IsCancellationRequested)
            {
            }
            catch (SocketException) when (_cancellation.IsCancellationRequested)
            {
            }

            _cancellation.Dispose();
        }

        private async Task<ObservedRequest> ServeAsync(CancellationToken cancellationToken)
        {
            using var client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            await using var stream = client.GetStream();
            var request = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);
            var body = Encoding.UTF8.GetBytes(_response);
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {_statusCode}\r\nContent-Type: {_contentType}\r\n" +
                $"Content-Length: {body.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, cancellationToken).ConfigureAwait(false);
            await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
            return request;
        }

        private static async Task<ObservedRequest> ReadRequestAsync(
            Stream stream,
            CancellationToken cancellationToken)
        {
            var headerBytes = new List<byte>();
            var terminator = "\r\n\r\n"u8.ToArray();
            while (!headerBytes.TakeLast(terminator.Length).SequenceEqual(terminator))
            {
                var buffer = new byte[1];
                var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0) throw new EndOfStreamException("HTTP request ended before its headers completed.");

                headerBytes.Add(buffer[0]);
            }

            var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
            var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            var requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var headers = lines.Skip(1)
                .Select(static line => line.Split(':', 2, StringSplitOptions.TrimEntries))
                .ToDictionary(static parts => parts[0], static parts => parts[1],
                    StringComparer.OrdinalIgnoreCase);
            JsonElement body = default;
            if (headers.TryGetValue("Content-Length", out var contentLength) &&
                int.TryParse(contentLength, out var length) && length > 0)
            {
                var bodyBytes = new byte[length];
                await stream.ReadExactlyAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
                using var document = JsonDocument.Parse(bodyBytes);
                body = document.RootElement.Clone();
            }

            return new ObservedRequest(
                requestLine[0],
                requestLine[1],
                headers,
                body);
        }
    }

    private sealed record ObservedRequest(
        string Method,
        string Path,
        IReadOnlyDictionary<string, string> Headers,
        JsonElement Body);
}

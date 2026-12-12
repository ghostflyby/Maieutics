using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Providers;
using Maieutics.Providers.Anthropic;
using Microsoft.Extensions.AI;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class AnthropicProviderTests
{
    [Fact(Timeout = 15_000)]
    public async Task ServerFetchAndExecutionPreserveTheirCallIdsAndResults()
    {
        await using var server = new FakeAnthropicServer(
            """
            data: {"type":"content_block_start","index":0,"content_block":{"type":"server_tool_use","id":"fetch","name":"web_fetch","input":{"url":"https://example.org/"}}}

            data: {"type":"content_block_stop","index":0}

            data: {"type":"content_block_start","index":1,"content_block":{"type":"web_fetch_tool_result","tool_use_id":"fetch","content":{"type":"web_fetch_result","url":"https://example.org/"}}}

            data: {"type":"content_block_stop","index":1}

            data: {"type":"content_block_start","index":2,"content_block":{"type":"server_tool_use","id":"code","name":"bash_code_execution","input":{"command":"echo ok"}}}

            data: {"type":"content_block_stop","index":2}

            data: {"type":"content_block_start","index":3,"content_block":{"type":"bash_code_execution_tool_result","tool_use_id":"code","content":{"type":"bash_code_execution_result","stdout":"ok"}}}

            data: {"type":"content_block_stop","index":3}

            data: {"type":"message_stop"}

            """);
        using var client = new AnthropicMessagesChatClient("claude-test", "fixture", server.Endpoint);
        var token = TestContext.Current.CancellationToken;
        var options = new ChatOptions { Tools = [new HostedWebFetchTool(), new HostedCodeInterpreterTool()] };
        var parts = new List<AIContent>();
        await foreach (var update in client.GetStreamingResponseAsync("hello", options, token))
            parts.AddRange(update.Contents);
        var tools = (await server.Request.WaitAsync(token)).Body.GetProperty("tools");
        Assert.Equal("web_fetch_20250910", tools[0].GetProperty("type").GetString());
        Assert.Equal("code_execution_20250825", tools[1].GetProperty("type").GetString());
        Assert.Equal("fetch", Assert.Single(parts.OfType<WebSearchToolCallContent>()).CallId);
        var fetch = Assert.Single(parts.OfType<WebSearchToolResultContent>());
        Assert.Equal("fetch", fetch.CallId);
        Assert.NotNull(fetch.Outputs);
        Assert.Equal("https://example.org/", Assert.IsType<TextContent>(Assert.Single(fetch.Outputs)).Text);
        Assert.Equal("code", Assert.Single(parts.OfType<CodeInterpreterToolCallContent>()).CallId);
        var code = Assert.Single(parts.OfType<CodeInterpreterToolResultContent>());
        Assert.Equal("code", code.CallId);
        Assert.NotNull(code.Outputs);
        Assert.Equal("ok", Assert.IsType<TextContent>(Assert.Single(code.Outputs)).Text);
    }

    [Fact(Timeout = 15_000)]
    public async Task StreamsTextUsingConfiguredEndpointApiKeyAndModel()
    {
        await using var server = new FakeAnthropicServer(CreateTextStream("Hello from Claude"));
        using var client = AnthropicChatClientFactory.Create(
            "claude-test",
            new AnthropicSourceOptions("configured-key", server.Endpoint));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           "Say hello",
                           cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        var request = await server.Request.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/v1/messages", request.Path);
        Assert.Equal("configured-key", request.Headers["x-api-key"]);
        Assert.Equal("claude-test", request.Body.GetProperty("model").GetString());
        Assert.True(request.Body.GetProperty("stream").GetBoolean());
        Assert.Equal("Hello from Claude", string.Concat(updates.SelectMany(static update => update.Contents)
            .OfType<TextContent>()
            .Select(static content => content.Text)));
    }

    [Fact(Timeout = 15_000)]
    public async Task MapsStreamingToolUseToFunctionCallContent()
    {
        await using var server = new FakeAnthropicServer(CreateToolStream());
        using var client = AnthropicChatClientFactory.Create(
            "claude-test",
            new AnthropicSourceOptions("configured-key", server.Endpoint));

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(
                           "Call the echo tool",
                           cancellationToken: TestContext.Current.CancellationToken))
            updates.Add(update);

        await server.Request.WaitAsync(TestContext.Current.CancellationToken);
        var call = Assert.Single(updates.SelectMany(static update => update.Contents)
            .OfType<FunctionCallContent>());
        Assert.Equal("toolu_test", call.CallId);
        Assert.Equal("echo", call.Name);
        Assert.Contains("hello", JsonSerializer.Serialize(call.Arguments));
    }

    [Fact(Timeout = 15_000)]
    public async Task StreamingErrorEventFailsTheProviderStream()
    {
        await using var server = new FakeAnthropicServer("""
                                                         event: error
                                                         data: {"type":"error","error":{"type":"overloaded_error","message":"Overloaded"}}
                                                         """);
        using var client = AnthropicChatClientFactory.Create(
            "claude-test",
            new AnthropicSourceOptions("configured-key", server.Endpoint));

        var failure = await Assert.ThrowsAsync<AgentProviderException>(() => ConsumeAsync(client, TestContext.Current.CancellationToken));
        Assert.Equal(AgentProviderFailureKind.Unavailable, failure.Kind);
        Assert.Equal("overloaded_error", failure.ProviderCode);
        Assert.Null(failure.StatusCode);
        await server.Request.WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact(Timeout = 10_000)]
    public async Task CancellationInterruptsAnActiveProviderStream()
    {
        using var client = new AnthropicMessagesChatClient(
            "claude-test",
            "configured-key",
            null,
            new StreamingResponseHandler(
                "event: content_block_delta\n" +
                "data: {\"type\":\"content_block_delta\",\"index\":0," +
                "\"delta\":{\"type\":\"text_delta\",\"text\":\"partial\"}}\n\n"));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            TestContext.Current.CancellationToken);
        await using var updates = client.GetStreamingResponseAsync(
                "Say hello",
                cancellationToken: cancellation.Token)
            .GetAsyncEnumerator(cancellation.Token);

        Assert.True(await updates.MoveNextAsync());
        Assert.Equal("partial", updates.Current.Text);
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => { await updates.MoveNextAsync(); });
    }

    private static async Task ConsumeAsync(IChatClient client, CancellationToken cancellationToken)
    {
        await foreach (var _ in client.GetStreamingResponseAsync(
                           "Say hello",
                           cancellationToken: cancellationToken))
        {
        }
    }

    private static string CreateTextStream(string text)
    {
        return """
               event: message_start
               data: {"type":"message_start","message":{"id":"msg_test","type":"message","role":"assistant","model":"claude-test","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":0}}}

               event: content_block_start
               data: {"type":"content_block_start","index":0,"content_block":{"type":"text","text":""}}

               event: content_block_delta
               data: {"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":TEXT_PLACEHOLDER}}

               event: content_block_stop
               data: {"type":"content_block_stop","index":0}

               event: message_delta
               data: {"type":"message_delta","delta":{"stop_reason":"end_turn","stop_sequence":null},"usage":{"output_tokens":1}}

               event: message_stop
               data: {"type":"message_stop"}

               """.Replace("TEXT_PLACEHOLDER",
            JsonSerializer.Serialize(text), StringComparison.Ordinal);
    }

    private static string CreateToolStream()
    {
        return """
               event: message_start
               data: {"type":"message_start","message":{"id":"msg_tool","type":"message","role":"assistant","model":"claude-test","content":[],"stop_reason":null,"stop_sequence":null,"usage":{"input_tokens":1,"output_tokens":0}}}

               event: content_block_start
               data: {"type":"content_block_start","index":0,"content_block":{"type":"tool_use","id":"toolu_test","name":"echo","input":{}}}

               event: content_block_delta
               data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"{\"text\":"}}

               event: content_block_delta
               data: {"type":"content_block_delta","index":0,"delta":{"type":"input_json_delta","partial_json":"\"hello\"}"}}

               event: content_block_stop
               data: {"type":"content_block_stop","index":0}

               event: message_delta
               data: {"type":"message_delta","delta":{"stop_reason":"tool_use","stop_sequence":null},"usage":{"output_tokens":1}}

               event: message_stop
               data: {"type":"message_stop"}

               """;
    }

    private sealed class FakeAnthropicServer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);

        public FakeAnthropicServer(string response)
        {
            _listener.Start();
            var endpoint = (IPEndPoint)_listener.LocalEndpoint;
            Endpoint = new Uri($"http://127.0.0.1:{endpoint.Port}");
            Request = ServeAsync(response, _cancellation.Token);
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

        private async Task<ObservedRequest> ServeAsync(string response, CancellationToken cancellationToken)
        {
            using var client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            await using var stream = client.GetStream();
            var request = await ReadRequestAsync(stream, cancellationToken).ConfigureAwait(false);

            var body = Encoding.UTF8.GetBytes(response);
            var headers = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nContent-Length: {body.Length}\r\n" +
                "Connection: close\r\n\r\n");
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
            var contentLength = int.Parse(headers["Content-Length"]);
            var bodyBytes = new byte[contentLength];
            await stream.ReadExactlyAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(bodyBytes);
            return new ObservedRequest(
                requestLine[0],
                requestLine[1],
                headers,
                document.RootElement.Clone());
        }
    }

    private sealed record ObservedRequest(
        string Method,
        string Path,
        IReadOnlyDictionary<string, string> Headers,
        JsonElement Body);

    private sealed class StreamingResponseHandler(string response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            var responseMessage = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new BlockingSseStream(Encoding.UTF8.GetBytes(response)))
            };
            responseMessage.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(responseMessage);
        }
    }

    private sealed class BlockingSseStream(byte[] contents) : Stream
    {
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int _, int count)
        {
            throw new NotSupportedException();
        }

        public override async ValueTask<int> ReadAsync(
            Memory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            if (_offset < contents.Length)
            {
                var count = Math.Min(buffer.Length, contents.Length - _offset);
                contents.AsMemory(_offset, count).CopyTo(buffer);
                _offset += count;
                return count;
            }

            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }

        public override void Flush()
        {
        }

        public override long Seek(long _, SeekOrigin origin)
        {
            throw new NotSupportedException();
        }

        public override void SetLength(long value)
        {
            throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int _, int count)
        {
            throw new NotSupportedException();
        }
    }
}

using System.Net;
using System.Net.Sockets;
using System.Text;
using Maieutics.Providers;
using Maieutics.Providers.OpenAI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Product.Tests;

[Collection(ProductIntegrationCollection.Name)]
public sealed class AzureOpenAiProviderTests
{
    [Fact(Timeout = 15_000)]
    public async Task UsesDeploymentUrlApiVersionAndApiKeyHeader()
    {
        await using var server = new FakeAzureServer(ChatCompletionBody());
        var factory = new OpenAiChatClientFactory();
        var source = factory.BindSource("azure", Configuration(server.Endpoint, apiKey: "azure-key"));

        using var client = source.Create("ignored-model", []);
        var response = await client.GetResponseAsync(
            "Say hello",
            cancellationToken: TestContext.Current.CancellationToken);

        var request = await server.Request.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("POST", request.Method);
        Assert.Equal(
            "/openai/deployments/my-deployment/chat/completions?api-version=2024-10-21",
            request.Path);
        Assert.Equal("azure-key", request.Headers["api-key"]);
        Assert.False(request.Headers.ContainsKey("Authorization"));
        Assert.Equal("Hello from Azure", response.Text);
    }

    [Fact(Timeout = 15_000)]
    public async Task EntraIdTokenHookSuppliesTheBearerToken()
    {
        await using var server = new FakeAzureServer(ChatCompletionBody());
        var factory = new OpenAiChatClientFactory(azureTokens: new FixedTokenProvider("entra-token"));
        var source = factory.BindSource("azure", Configuration(
            server.Endpoint,
            apiKey: null,
            authentication: "EntraId"));

        using var client = source.Create("my-deployment", []);
        await client.GetResponseAsync("Say hello", cancellationToken: TestContext.Current.CancellationToken);

        var request = await server.Request.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Equal("Bearer entra-token", request.Headers["Authorization"]);
        Assert.False(request.Headers.ContainsKey("api-key"));
    }

    [Fact(Timeout = 15_000)]
    public void DeploymentAndApiVersionChangeTheGenerationKey()
    {
        _ = TestContext.Current.CancellationToken;
        var factory = new OpenAiChatClientFactory();
        var first = factory.BindSource("first", Configuration(
            new Uri("https://resource.openai.azure.com/"), "key", deployment: "one"));
        var second = factory.BindSource("second", Configuration(
            new Uri("https://resource.openai.azure.com/"), "key", deployment: "two"));

        Assert.NotEqual(first.ClientGenerationKey, second.ClientGenerationKey);
    }

    [Fact(Timeout = 15_000)]
    public void CapabilityRegistryTreatsAzureOpenAiAsAKnownVendor()
    {
        _ = TestContext.Current.CancellationToken;
        var registry = CapabilityRegistry.Create(
            new ConfigurationBuilder().Build());
        var source = new OpenAiChatClientFactory().BindSource("azure", Configuration(
            new Uri("https://resource.openai.azure.com/"),
            "key",
            apiFlavor: "Responses"));

        var resolution = registry.Resolve(source, "my-deployment");

        Assert.True(resolution.KnownVendor);
        Assert.Equal("azure-openai", resolution.VendorId);
        Assert.Contains("ImageInput", resolution.Effective);
        Assert.Contains("ApplyPatch", resolution.Effective);
    }

    private static IConfigurationSection Configuration(
        Uri endpoint,
        string? apiKey,
        string authentication = "ApiKey",
        string deployment = "my-deployment",
        string apiVersion = "2024-10-21",
        string apiFlavor = "ChatCompletions")
    {
        var values = new Dictionary<string, string?>
        {
            ["Source:Provider"] = "OpenAI",
            ["Source:ApiFlavor"] = apiFlavor,
            ["Source:Endpoint"] = endpoint.AbsoluteUri,
            ["Source:Authentication"] = authentication,
            ["Source:Deployment"] = deployment,
            ["Source:ApiVersion"] = apiVersion
        };
        if (apiKey is not null) values["Source:ApiKey"] = apiKey;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build().GetSection("Source");
    }

    private static string ChatCompletionBody()
    {
        return """
               {"id":"chatcmpl-test","object":"chat.completion","created":1,"model":"my-deployment",
                "choices":[{"index":0,"message":{"role":"assistant","content":"Hello from Azure"},
                "finish_reason":"stop"}],"usage":{"prompt_tokens":3,"completion_tokens":4,"total_tokens":7}}
               """;
    }

    private sealed class FixedTokenProvider(string token) : IAzureOpenAiTokenProvider
    {
        public ValueTask<string> GetTokenAsync(CancellationToken cancellationToken)
        {
            return ValueTask.FromResult(token);
        }
    }

    private sealed class FakeAzureServer : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancellation = new();
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string _response;

        public FakeAzureServer(string response)
        {
            _response = response;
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
                "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n" +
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
            var contentLength = int.Parse(headers["Content-Length"]);
            var bodyBytes = new byte[contentLength];
            await stream.ReadExactlyAsync(bodyBytes, cancellationToken).ConfigureAwait(false);
            return new ObservedRequest(requestLine[0], requestLine[1], headers);
        }
    }

    private sealed record ObservedRequest(
        string Method,
        string Path,
        IReadOnlyDictionary<string, string> Headers);
}

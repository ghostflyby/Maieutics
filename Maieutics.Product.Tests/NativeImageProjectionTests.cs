using System.ClientModel;
using System.ClientModel.Primitives;
using System.Net;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Frontend;
using Maieutics.Persistence;
using Maieutics.Providers.Anthropic;
using Microsoft.Extensions.AI;
using OpenAI;

namespace Maieutics.Product.Tests;

public sealed class NativeImageProjectionTests
{
    [Fact(Timeout = 30_000)]
    public async Task WorkspaceImageToolStagesTheOriginalBinaryWithItsResourceReference()
    {
        var token = TestContext.Current.CancellationToken;
        using var workspace = TemporaryWorkspace.Create();
        using var objects = TemporaryWorkspace.Create();
        var store = new ObjectStore(objects.Path);
        var tools = new WorkspaceFunctions(SessionWorkspaceRouter.Fixed(Workspace.Create(workspace.Path, workspace.Path)), imageStore: store);
        var tool = Assert.Single(tools.Functions, function => function.Name == "read_image");
        var context = new AgentToolContext(AgentSessionId.Create(), AgentRunId.Create(), AgentToolCallId.Create(),
            static (_, _) => ValueTask.CompletedTask);
        var arguments = new AIFunctionArguments
        {
            ["uri"] = "workspace://local/probe.png",
            Context = new Dictionary<object, object?> { [typeof(AgentToolContext)] = context }
        };
        byte[] image = [137, 80, 78, 71, 13, 10, 26, 10, 1];
        await File.WriteAllBytesAsync(Path.Combine(workspace.Path, "probe.png"), image, token);

        var result = Assert.IsType<JsonElement>(await tool.InvokeAsync(arguments, token));

        Assert.Equal("workspace://local/probe.png", result.GetProperty("uri").GetString());
        var reference = Assert.Single(context.Images);
        Assert.Equal("image/png", reference.MediaType);
        await using var content = store.Open(reference.Sha256);
        using var copied = new MemoryStream();
        await content.CopyToAsync(copied, token);
        Assert.Equal(image, copied.ToArray());
    }

    [Theory(Timeout = 30_000)]
    [InlineData("chat", "image_url")]
    [InlineData("responses", "input_image")]
    [InlineData("anthropic", "image")]
    public async Task ProviderSerializesNativeImageInput(string provider, string contentType)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var handler = new CaptureHandler();
        using var http = new HttpClient(handler, disposeHandler: false);
        var openAi = new OpenAIClient(new ApiKeyCredential("fixture-key"), new OpenAIClientOptions
        {
            Endpoint = new Uri("https://fixture.invalid/v1"),
            Transport = new HttpClientPipelineTransport(http)
        });
        using var client = provider switch
        {
            "chat" => openAi.GetChatClient("fixture").AsIChatClient(),
#pragma warning disable OPENAI001
            "responses" => openAi.GetResponsesClient().AsIChatClient("fixture"),
#pragma warning restore OPENAI001
            "anthropic" => new AnthropicMessagesChatClient("fixture", "fixture-key", null, handler),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        byte[] image = [137, 80, 78, 71, 13, 10, 26, 10];

        var error = await Record.ExceptionAsync(async () =>
        {
            await foreach (var _ in client.GetStreamingResponseAsync(
                               [new ChatMessage(ChatRole.User, [new DataContent(image, "image/png")])],
                               cancellationToken: cancellationToken)) { }
        });

        Assert.NotNull(error);
        using var request = JsonDocument.Parse(Assert.IsType<string>(handler.Body));
        var elements = provider switch
        {
            "chat" => request.RootElement.GetProperty("messages")[0].GetProperty("content"),
            "responses" => request.RootElement.GetProperty("input")[0].GetProperty("content"),
            _ => request.RootElement.GetProperty("messages")[0].GetProperty("content")
        };
        var block = Assert.Single(elements.EnumerateArray());
        Assert.Equal(contentType, block.GetProperty("type").GetString());
        Assert.Contains(Convert.ToBase64String(image), block.GetRawText(), StringComparison.Ordinal);
    }

    [Fact]
    public void SubscribersProjectOnlyTheirNegotiatedMedia()
    {
        var digest = new string('a', 64);
        using var result = JsonDocument.Parse($$"""
            {"status":"ok","images":[{"sha256":"{{digest}}","size":8,"mediaType":"image/png","uri":"workspace://local/probe.png"}]}
            """);
        var frame = new FrontendEventFrame("tool.finished", CallId: "call", Result: result.RootElement)
        {
            SupportsImageDelivery = true
        };

        Assert.Null(FrontendMediaProjection.Project(frame, false).Images);
        Assert.Null(FrontendMediaProjection.Project(frame with { SupportsImageDelivery = false }, true).Images);
        var image = Assert.Single(Assert.IsType<FrontendImageAttachment[]>(FrontendMediaProjection.Project(frame, true).Images));
        Assert.Equal($"/v1/objects/{digest}", image.Href);
        Assert.Equal("workspace://local/probe.png", image.Uri);
        Assert.Null(frame.Images);
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        internal string? Body { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is { } content)
                Body = await content.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = new StringContent("""{"error":{"message":"Fixture captured request"}}""")
            };
        }
    }
}

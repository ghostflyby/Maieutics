using System.Text.Json;
using Maieutics.Providers;

namespace Maieutics.Product.Tests;

/// <summary>Rich model discovery normalizes the metadata spellings common gateways return and
/// ignores everything it does not recognize.</summary>
public sealed class ModelDiscoveryMetadataTests
{
    [Fact]
    public void OpenRouterShapedMetadataIsRead()
    {
        using var document = JsonDocument.Parse("""
            {
              "id": "openai/gpt-test",
              "context_length": 200000,
              "architecture": { "input_modalities": ["text", "image"], "output_modalities": ["text"] },
              "top_provider": { "max_completion_tokens": 16384 },
              "supported_parameters": ["tools"]
            }
            """);
        var model = document.RootElement;

        Assert.Equal(200000, ModelDiscoveryMetadata.ReadContextWindow(model));
        Assert.Equal(16384, ModelDiscoveryMetadata.ReadMaxOutputTokens(model));
        Assert.Equal(["text", "image"], ModelDiscoveryMetadata.ReadModalities(model, input: true));
        Assert.Equal(["text"], ModelDiscoveryMetadata.ReadModalities(model, input: false));
    }

    [Fact]
    public void VllmAndLiteLlmShapedMetadataIsRead()
    {
        using var document = JsonDocument.Parse("""
            { "id": "local/model", "max_model_len": 32768, "max_tokens": 8192 }
            """);
        var model = document.RootElement;

        Assert.Equal(32768, ModelDiscoveryMetadata.ReadContextWindow(model));
        Assert.Equal(8192, ModelDiscoveryMetadata.ReadMaxOutputTokens(model));
    }

    [Fact]
    public void AnthropicCapabilitiesBecomeInputModalities()
    {
        using var document = JsonDocument.Parse("""
            {
              "id": "claude-modern",
              "max_input_tokens": 1000000,
              "max_tokens": 64000,
              "capabilities": { "image_input": true, "pdf_input": true, "thinking": true }
            }
            """);
        var model = document.RootElement;

        Assert.Equal(1000000, ModelDiscoveryMetadata.ReadContextWindow(model));
        Assert.Equal(64000, ModelDiscoveryMetadata.ReadMaxOutputTokens(model));
        var modalities = Assert.IsAssignableFrom<IReadOnlyList<string>>(
            ModelDiscoveryMetadata.ReadModalities(model, input: true));
        Assert.Contains("image", modalities);
        Assert.Contains("pdf", modalities);
    }

    [Fact]
    public void GenerationMethodsAndStringNumbersAreRead()
    {
        using var document = JsonDocument.Parse("""
            { "id": "gemini-test", "max_output_tokens": "65536", "supportedGenerationMethods": ["generateContent", "countTokens"] }
            """);
        var model = document.RootElement;

        Assert.Equal(65536, ModelDiscoveryMetadata.ReadMaxOutputTokens(model));
        Assert.Equal(["generateContent", "countTokens"],
            ModelDiscoveryMetadata.ReadGenerationMethods(model));
    }

    [Fact]
    public void UnknownMetadataStaysNull()
    {
        using var document = JsonDocument.Parse("""{ "id": "plain" }""");
        var model = document.RootElement;

        Assert.Null(ModelDiscoveryMetadata.ReadContextWindow(model));
        Assert.Null(ModelDiscoveryMetadata.ReadMaxOutputTokens(model));
        Assert.Null(ModelDiscoveryMetadata.ReadModalities(model, input: true));
        Assert.Null(ModelDiscoveryMetadata.ReadGenerationMethods(model));
    }
}

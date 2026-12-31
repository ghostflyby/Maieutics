using Maieutics.Agent;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Providers;

internal interface IConfiguredChatClientFactory
{
    string ProviderName { get; }

    IConfiguredChatClientSource BindSource(string sourceId, IConfigurationSection configuration);
}

internal interface IConfiguredChatClientSource : IDisposable
{
    void IDisposable.Dispose() { }

    string ProviderName { get; }

    object ClientGenerationKey { get; }

    AgentModelCapabilities Capabilities { get; }

    /// <summary>Gets the provider API endpoint, when one is configured.</summary>
    Uri? EndpointUri { get; }

    /// <summary>Gets the vendor identity owning this source, when one is configured.</summary>
    string? Vendor { get; }

    /// <summary>
    ///     Gets the provider-neutral capability names the source's API format can express. An
    ///     unknown or unsupported format returns an empty list.
    /// </summary>
    IReadOnlyList<string> FormatCapabilities { get; }

    /// <summary>
    ///     Creates the chat client for one model. <paramref name="resolvedCapabilities" /> is the
    ///     effective capability set resolved for this source and model; adapters use it to gate
    ///     wire-specific features whose availability is not implied by the API format alone.
    /// </summary>
    IChatClient Create(string model, IReadOnlyList<string> resolvedCapabilities);

    /// <summary>
    ///     Creates the chat client with the profile-level request controls (output ceiling and
    ///     reasoning effort) that a source's own defaults may not express. A source that has no
    ///     use for them keeps the default implementation.
    /// </summary>
    IChatClient Create(
        string model,
        ChatClientProfileSettings settings,
        IReadOnlyList<string> resolvedCapabilities) =>
        Create(model, resolvedCapabilities);
}

/// <summary>Request controls a model profile can override on its source. A null member keeps
/// the source's configured value.</summary>
internal sealed record ChatClientProfileSettings(
    int? MaxOutputTokens = null,
    string? ReasoningEffort = null,
    bool EnableWebFetch = false,
    bool EnableCodeInterpreter = false,
    string? FileSearchVectorStoreId = null)
{
    internal static ChatClientProfileSettings Default { get; } = new();

    internal void Validate()
    {
        if (FileSearchVectorStoreId is not null && string.IsNullOrWhiteSpace(FileSearchVectorStoreId))
            throw new ArgumentException("A file search vector store id must be nonempty.", nameof(FileSearchVectorStoreId));
        if (MaxOutputTokens is { } maxOutputTokens and < 1)
            throw new ArgumentOutOfRangeException(
                nameof(MaxOutputTokens),
                maxOutputTokens,
                "A model profile's MaxOutputTokens must be at least 1.");
        if (ReasoningEffort is not null && string.IsNullOrWhiteSpace(ReasoningEffort))
            throw new ArgumentException(
                "A model profile's ReasoningEffort must not be empty when present.",
                nameof(ReasoningEffort));
    }
}

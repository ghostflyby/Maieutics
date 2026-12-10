
namespace Maieutics.Plugins.Contributions;

/// <summary>
///     The declarative model-provider contribution kind. A plugin declares one or more provider
///     manifests under <c>extensions.ModelProvider</c>; the kernel interprets them into sources
///     and executes their HTTP/SSE protocols in C#, so a Tier 1 provider never needs a worker or
///     a network grant.
/// </summary>
internal sealed class ModelProviderContributionKind : ContributionKindContract
{
    public static readonly ModelProviderContributionKind Instance = new();

    public override string KindName => "ModelProvider";

    public override string? DataEntryName => null;

    public override string? ExtensionPointName => null;

    public override bool HasComputeForm => false;

    public override bool HasPublishForm => false;

    public override string? PublishCapability => null;

    public override bool HasDeclarativeRegistrations => false;

    public override ContributionKindMetadata Metadata { get; } = new(
        MaxDeclaredEntriesPerDeclaration: 16,
        MaxComputedEntries: null,
        StickyPerSourceKey: false,
        UsesKernelRetrySet: false,
        DefaultTimeouts: null,
        DeclarationInterpolation: false);
}

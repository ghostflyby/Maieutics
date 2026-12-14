namespace Maieutics.Plugins.Contributions;

internal sealed class WorkerProviderKind(string name) : ContributionKindContract
{
    public override string KindName => name;
    public override string? DataEntryName => null;
    public override string ExtensionPointName => name;
    public override bool HasComputeForm => true;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(32, 64, false, false, null, false);
}

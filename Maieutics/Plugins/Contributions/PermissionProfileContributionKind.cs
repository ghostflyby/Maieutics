namespace Maieutics.Plugins.Contributions;

internal sealed class PermissionProfileContributionKind : ContributionKindContract
{
    internal static readonly PermissionProfileContributionKind Instance = new();
    public override string KindName => "PermissionProfile";
    public override string? DataEntryName => null;
    public override string? ExtensionPointName => null;
    public override bool HasComputeForm => false;
    public override bool HasPublishForm => true;
    public override string PublishCapability => Control.ReplCapabilityName.PermissionsPublish;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(null, null, false, false, null, true);
}

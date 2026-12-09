using Maieutics.Agent;
using Maieutics.Execution;
using Maieutics.Permissions;

namespace Maieutics.Product.Tests;

/// <summary>The documented workspace permission tiers: the accepted configuration spellings,
/// the default when no preset is configured, the typed failure for a typo, and the per-access
/// read that lets a configuration reload switch tiers without restarting the host.</summary>
public sealed class PermissionPresetTests
{
    [Theory]
    [InlineData("read-only", "read-only")]
    [InlineData("READ-ONLY", "read-only")]
    [InlineData("Read-Only", "read-only")]
    [InlineData("workspace-write", "workspace-write")]
    [InlineData("WORKSPACE-WRITE", "workspace-write")]
    [InlineData("full-access", "full-access")]
    [InlineData("Full-Access", "full-access")]
    public void TheDocumentedSpellingsParseCaseInsensitively(string spelling, string canonicalName)
    {
        Assert.Equal(canonicalName, PermissionPresets.GetName(PermissionPresets.Parse(spelling)));
        Assert.True(PermissionPresets.TryParse(spelling, out var parsed));
        Assert.Equal(canonicalName, PermissionPresets.GetName(parsed));
    }

    [Fact]
    public void TheCanonicalSpellingRoundTripsThroughFormatting()
    {
        foreach (var preset in Enum.GetValues<PermissionPreset>())
            Assert.Equal(preset, PermissionPresets.Parse(PermissionPresets.GetName(preset)));
    }

    [Fact]
    public void AnAbsentPresetSelectsWorkspaceWrite()
    {
        Assert.Equal(PermissionPreset.WorkspaceWrite, PermissionPresets.Parse(null));
        Assert.Equal(
            PermissionPreset.WorkspaceWrite,
            new PermissionPresetSource(new UnconfiguredLayerSource()).Current);
        Assert.Equal(PermissionPreset.WorkspaceWrite, TestPermissionPolicies.Unconfigured().Preset);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("readonly")]
    [InlineData("read_write")]
    [InlineData("read only")]
    [InlineData("FullAccess")]
    [InlineData("unrestricted")]
    public void AnUnrecognizedPresetFailsWithATypedError(string spelling)
    {
        var failure = Assert.Throws<PermissionException>(() => PermissionPresets.Parse(spelling));
        Assert.Equal("permission_preset_invalid", failure.Code);
        Assert.Contains("read-only", failure.Message, StringComparison.Ordinal);
        Assert.False(PermissionPresets.TryParse(spelling, out _));
    }

    [Fact]
    public void TheSourceReadsTheAcceptedSnapshotValueOnEveryAccess()
    {
        var layers = new MutablePresetLayerSource(PermissionPreset.ReadOnly);
        var source = new PermissionPresetSource(layers);
        var acquirer = new PermissionPolicyAcquirer(
            static () => new UnconfiguredLayerSource(),
            new NullVariableSource(),
            () => source.Current);

        Assert.Equal(PermissionPreset.ReadOnly, acquirer.Preset);

        layers.Preset = PermissionPreset.FullAccess;
        Assert.Equal(PermissionPreset.FullAccess, acquirer.Preset);

        layers.Preset = PermissionPreset.WorkspaceWrite;
        Assert.Equal(PermissionPreset.WorkspaceWrite, acquirer.Preset);
    }

    [Theory]
    [InlineData("read-only")]
    [InlineData("READ-ONLY")]
    [InlineData("workspace-write")]
    [InlineData("full-access")]
    public void TheConfigurationOptionsAcceptTheDocumentedSpellings(string spelling)
    {
        var options = new MaieuticsPermissionsOptions { Preset = spelling };
        options.Validate();
        Assert.Equal(
            PermissionPresets.GetName(PermissionPresets.Parse(spelling)),
            PermissionPresets.GetName(PermissionPresets.Parse(options.Preset)));
    }

    [Fact]
    public void TheConfigurationOptionsRejectAnInvalidPreset()
    {
        var failure = Assert.Throws<PermissionException>(
            () => new MaieuticsPermissionsOptions { Preset = "readonly" }.Validate());
        Assert.Equal("permission_preset_invalid", failure.Code);
    }

    private sealed class UnconfiguredLayerSource : IPermissionLayerSource
    {
        public PermissionLayer? AppDefaults => null;

        public PermissionLayer? WorkspaceProfile => null;

        public PermissionLayer? GetSessionOverride(AgentSessionId sessionId) => null;
    }

    private sealed class MutablePresetLayerSource(PermissionPreset preset) : IPermissionLayerSource
    {
        internal PermissionPreset Preset { get; set; } = preset;

        public PermissionLayer? AppDefaults => null;

        public PermissionLayer? WorkspaceProfile => null;

        PermissionPreset IPermissionLayerSource.Preset => Preset;

        public PermissionLayer? GetSessionOverride(AgentSessionId sessionId) => null;
    }

    private sealed class NullVariableSource : IPermissionVariableSource
    {
        public string? GetVariable(string name) => null;
    }
}

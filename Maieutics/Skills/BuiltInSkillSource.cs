using System.Collections.Immutable;
using Maieutics.Agent;

namespace Maieutics.Skills;

internal sealed record BuiltInSkillSource(string Name, string Description, string[] Tools,
    AgentModelCapabilities[] Capabilities, AgentOutputTargetKind[] OutputTargets, IBundledAssets Assets)
{
    internal static ImmutableArray<SkillDescriptor> Load(IBundledAssets assets)
    {
        ArgumentNullException.ThrowIfNull(assets);
        using var reader = new StreamReader(Open(assets, "index.tsv"));
        var guides = ImmutableArray.CreateBuilder<SkillDescriptor>();
        while (reader.ReadLine() is { } row)
        {
            var fields = row.Split('\t');
            var entry = new BuiltInSkillSource(fields[0], fields[1], Names(fields[2]),
                Array.ConvertAll(Names(fields[3]), Enum.Parse<AgentModelCapabilities>),
                Array.ConvertAll(Names(fields[4]), Enum.Parse<AgentOutputTargetKind>),
                assets);
            guides.Add(new SkillDescriptor(entry.Name, entry.Description, SkillSource.BuiltIn, string.Empty, BuiltIn: entry));
        }
        return guides.ToImmutable();

        static string[] Names(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    private static Stream Open(IBundledAssets assets, string path) =>
        assets.OpenRead("Skills/" + path)
        ?? throw new InvalidDataException($"Missing bundled skill resource {path}.");

    internal Stream OpenBody() => Open(Assets, Name + ".md");

    internal Stream? TryOpenCompanion(IReadOnlyList<string> segments)
    {
        if (segments.Count != 1) return null;
        var fileName = segments[0];
        if (!fileName.EndsWith(".md", StringComparison.Ordinal)) return null;
        var stem = fileName[..^3];
        if (!SkillDescriptor.IsValidName(stem)) return null;
        return Assets.OpenRead($"Skills/maieutics-{stem}.md")
               ?? Assets.OpenRead($"Skills/{stem}.md");
    }

    internal bool Matches(IReadOnlySet<string> tools, AgentModelCapabilities capabilities,
        AgentOutputTargetKind? target) =>
        Tools.All(tools.Contains) && Capabilities.All(required => (capabilities & required) == required)
        && (OutputTargets.Length == 0 || target is { } kind && OutputTargets.Contains(kind));
}

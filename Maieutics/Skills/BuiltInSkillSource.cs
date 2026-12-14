using System.Collections.Immutable;
using Maieutics.Agent;

namespace Maieutics.Skills;

internal sealed record BuiltInSkillSource(string Name, string Description, string[] Tools,
    AgentModelCapabilities[] Capabilities, AgentOutputTargetKind[] OutputTargets)
{
    internal static ImmutableArray<SkillDescriptor> Load()
    {
        using var reader = new StreamReader(Open("index.tsv"));
        var guides = ImmutableArray.CreateBuilder<SkillDescriptor>();
        while (reader.ReadLine() is { } row)
        {
            var fields = row.Split('\t');
            var entry = new BuiltInSkillSource(fields[0], fields[1], Names(fields[2]),
                Array.ConvertAll(Names(fields[3]), Enum.Parse<AgentModelCapabilities>),
                Array.ConvertAll(Names(fields[4]), Enum.Parse<AgentOutputTargetKind>));
            guides.Add(new SkillDescriptor(entry.Name, entry.Description, SkillSource.BuiltIn, string.Empty, BuiltIn: entry));
        }
        return guides.ToImmutable();

        static string[] Names(string list) => list.Split(',', StringSplitOptions.RemoveEmptyEntries);
    }

    private static Stream Open(string path) =>
        typeof(BuiltInSkillSource).Assembly.GetManifestResourceStream("Skills/" + path)
        ?? throw new InvalidDataException($"Missing embedded skill resource {path}.");

    internal Stream OpenBody() => Open(Name + ".md");

    internal bool Matches(IReadOnlySet<string> tools, AgentModelCapabilities capabilities,
        AgentOutputTargetKind? target) =>
        Tools.All(tools.Contains) && Capabilities.All(required => (capabilities & required) == required)
        && (OutputTargets.Length == 0 || target is { } kind && OutputTargets.Contains(kind));
}

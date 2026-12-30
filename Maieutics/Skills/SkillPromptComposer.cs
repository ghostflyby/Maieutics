using System.Text;
using Maieutics.Agent;

namespace Maieutics.Skills;

/// <summary>Composes the skill catalog section appended to a run's system prompt (ADR 0039).
/// Only names, descriptions, and <c>skill://</c> pointers ride the prompt — bodies are read
/// on demand — and entries are grouped by source so plugin-contributed entries (stages 2-3)
/// are presented as plugin context, not human policy. An empty catalog composes to null and
/// the base prompt passes through untouched.</summary>
internal static class SkillPromptComposer
{
    /// <summary>The most entries the composed section carries. Per-item bounds alone
    /// (256/root, 1024-char descriptions) would admit a ~550 KB hostile catalog onto every
    /// request; the section gets its own total budget.</summary>
    internal const int MaximumComposedEntries = 128;

    /// <summary>The character budget of the composed section, headers included.</summary>
    internal const int MaximumComposedCharacters = 32 * 1024;

    internal static string? Compose(string? basePrompt, SkillCatalogSnapshot snapshot,
        IReadOnlySet<string>? tools = null, AgentModelCapabilities capabilities = AgentModelCapabilities.None,
        AgentOutputTargetKind? target = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        tools ??= System.Collections.Frozen.FrozenSet<string>.Empty;
        var applicable = snapshot.Skills.Where(skill => skill.BuiltIn is null ||
            skill.BuiltIn.Matches(tools, capabilities, target)).ToArray();
        if (applicable.Length == 0) return null;

        var output = new StringBuilder();
        if (basePrompt is { Length: > 0 } trimmed)
        {
            output.Append(trimmed.TrimEnd());
            output.Append("\n\n");
        }

        output.AppendLine("## Skills");
        output.AppendLine();
        output.AppendLine(
            "The following skills are available. Each is a named, reusable procedure; read its body with `read_text` on `skill://{name}` (and companion files referenced inside it with `skill://{name}/{relative-path}`) when a task matches.");
        var composed = 0;
        var omitted = 0;
        foreach (var group in applicable.GroupBy(static skill => skill.Source).OrderBy(static group => group.Key))
        {
            if (composed >= MaximumComposedEntries) break;
            output.AppendLine();
            output.AppendLine($"### {GroupTitle(group.Key)}");
            foreach (var skill in group)
            {
                if (composed >= MaximumComposedEntries ||
                    output.Length + skill.Name.Length + skill.Description.Length > MaximumComposedCharacters)
                {
                    omitted = applicable.Length - composed;
                    break;
                }

                output.AppendLine($"- {skill.Name}: {skill.Description} (skill://{skill.Name})");
                composed++;
            }
        }

        if (omitted > 0)
            output.AppendLine($"- ... {omitted} more skill(s) omitted (catalog exceeds the prompt-section budget)");
        return output.ToString();
    }

    private static string GroupTitle(SkillSource source)
    {
        return source switch
        {
            SkillSource.Workspace => "Workspace skills",
            SkillSource.User => "User skills",
            SkillSource.PluginDeclared => "Plugin skills",
            SkillSource.PluginGenerated => "Plugin-generated skills",
            SkillSource.PluginPublished => "Plugin-published skills",
            SkillSource.BuiltIn => "Built-in guides",
            _ => "Skills"
        };
    }
}

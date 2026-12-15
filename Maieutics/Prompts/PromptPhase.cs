namespace Maieutics.Prompts;

/// <summary>Canonical ordering phases for composed system instructions, from the most
/// cache-stable prefix to the most dynamic per-run text.</summary>
internal enum PromptPhase
{
    Base,
    Capabilities,
    Catalog,
    Workspace,
    Memory,
    Session,
    Task
}

internal static class PromptPhases
{
    internal static string ToWireName(PromptPhase phase)
    {
        return phase switch
        {
            PromptPhase.Base => "base",
            PromptPhase.Capabilities => "capabilities",
            PromptPhase.Catalog => "catalog",
            PromptPhase.Workspace => "workspace",
            PromptPhase.Memory => "memory",
            PromptPhase.Session => "session",
            PromptPhase.Task => "task",
            _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, "Unknown prompt phase.")
        };
    }

    internal static bool TryParse(string? name, out PromptPhase phase)
    {
        phase = name?.Trim().ToLowerInvariant() switch
        {
            "base" => PromptPhase.Base,
            "capabilities" => PromptPhase.Capabilities,
            "catalog" => PromptPhase.Catalog,
            "workspace" => PromptPhase.Workspace,
            "memory" => PromptPhase.Memory,
            "session" => PromptPhase.Session,
            "task" => PromptPhase.Task,
            _ => (PromptPhase)(-1)
        };
        return (int)phase >= 0;
    }
}

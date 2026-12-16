namespace Maieutics.Prompts;

/// <summary>Sanitized host context sent to a plugin compaction-prompt provider.</summary>
internal sealed record CompactionPromptContext(
    string? WorkspaceRoot,
    string Trigger,
    int TurnCount,
    int CutoffTurns,
    int RetainedTurns,
    int MaxSummaryCharacters);

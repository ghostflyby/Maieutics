namespace Maieutics.Prompts;

/// <summary>Identifies who authored one composed segment and fixes its intra-phase tie order.</summary>
internal enum PromptSourceKind
{
    Base,
    BuiltInCSharp,
    BuiltInPlugin,
    Plugin
}

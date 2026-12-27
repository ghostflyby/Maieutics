using System.Text.Json;
using Maieutics.Compatibility;

namespace Maieutics.Plugins.Contributions;

/// <summary>One compiled foreign hook declaration (shell command or kernel-hosted prompt).</summary>
internal sealed record ExternalHookDeclaration(
    string Name,
    string Event,
    string Type,
    string? Matcher,
    string? Command,
    string? Prompt,
    int TimeoutMs);

/// <summary>The internal compiled representation of sandboxed foreign shell hooks and
/// model-complete-backed foreign prompt hooks. It can never be approval-exempt: every
/// declaration is a security-relevant extension entry in the fingerprint and review.</summary>
internal sealed class ExternalHookCommandContributionKind : ContributionKindContract
{
    public const string ExtensionKind = "ExternalHookCommand";
    internal const int MaximumHooks = 64;
    internal const int MaximumCommandCharacters = 4_096;
    internal const int MaximumPromptCharacters = 8_192;

    private static readonly HashSet<string> SupportedEvents = new(StringComparer.Ordinal)
    {
        "PreToolUse", "PostToolUse", "UserPromptSubmit", "Stop",
        "SubagentStart", "SubagentStop", "PreCompact", "SessionStart"
    };

    public static readonly ExternalHookCommandContributionKind Instance = new();

    public override string KindName => ExtensionKind;
    public override string? DataEntryName => null;
    public override string? ExtensionPointName => null;
    public override bool HasComputeForm => false;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(
        MaximumHooks, null, false, false, null, false);

    internal static bool IsSupportedEvent(string? value) => value is not null && SupportedEvents.Contains(value);

    internal static ExternalHookDeclaration Parse(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            throw new JsonException("ExternalHookCommand entries must be objects.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in entry.EnumerateObject())
            if (!fields.Add(property.Name) ||
                property.Name is not ("name" or "event" or "type" or "matcher" or "command" or "prompt" or "timeoutMs"))
                throw new JsonException("ExternalHookCommand contains an unknown or repeated field.");

        var name = RequiredString(entry, "name", 1, 128);
        var hookEvent = RequiredString(entry, "event", 1, 64);
        if (!IsSupportedEvent(hookEvent))
            throw new JsonException($"Unsupported external hook event '{hookEvent}'.");
        var type = RequiredString(entry, "type", 1, 16);
        if (type is not ("command" or "prompt"))
            throw new JsonException($"Unsupported external hook type '{type}'.");

        string? matcher = null;
        if (entry.TryGetProperty("matcher", out var matcherElement) &&
            matcherElement.ValueKind != JsonValueKind.Null)
        {
            if (matcherElement.ValueKind != JsonValueKind.String ||
                matcherElement.GetString() is not { Length: >= 1 and <= 256 } matcherText)
                throw new JsonException("ExternalHookCommand matcher must be a string of 1-256 characters.");
            var matcherDiagnostics = new List<string>();
            if (!ToolAliasCatalog.TryCompileMatcher(matcherText, "external hook", matcherDiagnostics, out _))
                throw new JsonException(matcherDiagnostics.FirstOrDefault() ??
                                        $"ExternalHookCommand matcher '{matcherText}' cannot be mapped.");
            matcher = matcherText;
        }

        string? command = null;
        string? prompt = null;
        if (type == "command")
        {
            command = RequiredString(entry, "command", 1, MaximumCommandCharacters);
            if (command.Contains('\0')) throw new JsonException("ExternalHookCommand command contains a NUL character.");
            if (entry.TryGetProperty("prompt", out _))
                throw new JsonException("ExternalHookCommand command hooks must not carry a prompt.");
        }
        else
        {
            prompt = RequiredString(entry, "prompt", 1, MaximumPromptCharacters);
            if (prompt.Contains('\0')) throw new JsonException("ExternalHookCommand prompt contains a NUL character.");
            if (entry.TryGetProperty("command", out _))
                throw new JsonException("ExternalHookCommand prompt hooks must not carry a command.");
        }

        var ceilingMs = hookEvent == "Stop" ? 10_000 : 5_000;
        var timeoutMs = ceilingMs;
        if (entry.TryGetProperty("timeoutMs", out var timeoutElement))
        {
            if (timeoutElement.ValueKind != JsonValueKind.Number ||
                !timeoutElement.TryGetInt32(out var configured) || configured is < 1 or > 60_000)
                throw new JsonException("ExternalHookCommand timeoutMs must be an integer between 1 and 60000.");
            timeoutMs = Math.Min(configured, ceilingMs);
        }

        return new ExternalHookDeclaration(name, hookEvent, type, matcher, command, prompt, timeoutMs);
    }

    private static string RequiredString(JsonElement entry, string name, int minimum, int maximum)
    {
        if (!entry.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String ||
            value.GetString() is not { } text || text.Length < minimum || text.Length > maximum ||
            string.IsNullOrWhiteSpace(text))
            throw new JsonException($"ExternalHookCommand requires a non-blank string '{name}'.");
        return text;
    }
}

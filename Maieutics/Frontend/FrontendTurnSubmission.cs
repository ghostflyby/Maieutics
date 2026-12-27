using System.Collections.Immutable;
using System.Text.RegularExpressions;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Mcp;
using Maieutics.Skills;

namespace Maieutics.Frontend;

/// <summary>A validated, captured submission. Queued references remain unresolved until admission.</summary>
internal sealed record FrontendTurnSubmission
{
    internal const int MaxContextItems = 64;
    private static readonly int MaxCharacters = new AgentSessionOptions().MaxInputCharacters;
    private static readonly Regex MediaTypePattern = new(
        @"\A[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*/[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*\z",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private FrontendTurnSubmission(string text, FrontendStructuredInput? input)
    {
        Text = text;
        Input = input;
    }

    internal string SubmissionId { get; } = Guid.NewGuid().ToString("N");

    internal string Text { get; }
    internal FrontendStructuredInput? Input { get; }

    private readonly SemaphoreSlim _prepareGate = new(1, 1);
    private long _preparedEpoch = long.MinValue;
    private string? _preparedSessionId;
    private PreparedSubmission? _prepared;

    internal async Task<PreparedSubmission> GetOrPrepareAsync(
        long generationEpoch,
        string sessionId,
        Func<CancellationToken, Task<PreparedSubmission>> prepare,
        CancellationToken cancellationToken)
    {
        await _prepareGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_prepared is not null && _preparedEpoch == generationEpoch && _preparedSessionId == sessionId)
                return _prepared;
            var prepared = await prepare(cancellationToken).ConfigureAwait(false);
            _prepared = prepared;
            _preparedEpoch = generationEpoch;
            _preparedSessionId = sessionId;
            return prepared;
        }
        finally
        {
            _prepareGate.Release();
        }
    }

    internal static FrontendTurnSubmission Create(
        string? text,
        FrontendStructuredInput? input,
        int? maxCharacters = null)
    {
        var maximum = Math.Max(maxCharacters ?? MaxCharacters, MaxCharacters);
        if (maximum <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxCharacters), "The input limit must be positive.");
        if ((text is null) == (input is null))
            throw Invalid("Supply exactly one of text or input.");
        if (input is null)
        {
            if (string.IsNullOrWhiteSpace(text)) throw Invalid("The turn text must not be empty.");
            CheckSize(text.Length, maximum, maxCharacters is null
                ? FrontendErrors.InputTooLarge
                : FrontendErrors.SubmissionTooLarge);
            return new FrontendTurnSubmission(text, null);
        }

        if (input.Text is not { } authored) throw Invalid("input.text must be a string.");
        var context = input.Context ?? [];
        if (context.Count > MaxContextItems) throw Invalid($"At most {MaxContextItems} context items are allowed.");
        if (string.IsNullOrWhiteSpace(authored) && context.Count == 0)
            throw Invalid("Supply text or selected context.");
        if (context.Count > 0 && MaieuticsCommandLanguage.IsCommandCell(authored))
            throw Invalid("Remove selected context before executing a command.");

        long characters = authored.Length;
        var captured = ImmutableArray.CreateBuilder<FrontendInputContext>(context.Count);
        foreach (var item in context)
        {
            switch (item)
            {
                case FrontendPluginContext plugin when
                    plugin.Provider is { Length: > 0 and <= 64 } && plugin.Name is { Length: > 0 and <= 256 } &&
                    !plugin.Name.Any(char.IsControl) && plugin.Reference is { Length: 64 } &&
                    plugin.Reference.All(char.IsAsciiHexDigit):
                    characters += plugin.Provider.Length + plugin.Name.Length + plugin.Reference.Length;
                    captured.Add(plugin);
                    break;
                case FrontendSkillContext skill when SkillDescriptor.IsValidName(skill.Name):
                    characters += skill.Name.Length;
                    captured.Add(skill);
                    break;
                case FrontendPromptContext prompt when
                    prompt.ServerId is { Length: > 0 and <= 1024 } &&
                    McpPromptReferenceGrammar.IsValidServerIdSegment(prompt.ServerId) &&
                    McpPromptReferenceGrammar.IsValidPromptName(prompt.Name):
                    characters += prompt.ServerId.Length + prompt.Name.Length;
                    var arguments = prompt.Arguments ?? ImmutableDictionary<string, string>.Empty;
                    if (arguments.Count > MaxContextItems) throw Invalid("Too many prompt arguments.");
                    foreach (var (key, value) in arguments)
                    {
                        if (string.IsNullOrEmpty(key) || value is null) throw Invalid("Prompt arguments require names and string values.");
                        characters += (long)key.Length + value.Length;
                    }
                    captured.Add(prompt with { Arguments = arguments.ToImmutableDictionary(StringComparer.Ordinal) });
                    break;
                case FrontendObjectContext attachment when
                    attachment.Sha256 is { Length: 64 } sha && sha.All(static c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
                    attachment.MediaType is { Length: > 0 and <= 256 } mediaType && MediaTypePattern.IsMatch(mediaType) &&
                    attachment.Name is { Length: <= 1024 } name && !name.Any(char.IsControl):
                    characters += attachment.Sha256.Length + attachment.MediaType.Length + attachment.Name.Length;
                    captured.Add(attachment);
                    break;
                default:
                    throw Invalid("A selected context reference is invalid.");
            }
            CheckSize(characters, maximum, maxCharacters is null
                ? FrontendErrors.InputTooLarge
                : FrontendErrors.SubmissionTooLarge);
        }
        CheckSize(characters, maximum, maxCharacters is null
            ? FrontendErrors.InputTooLarge
            : FrontendErrors.SubmissionTooLarge);
        return new FrontendTurnSubmission(authored, new FrontendStructuredInput(authored, captured.ToImmutable()));
    }

    private static void CheckSize(long characters, int maximum, string code)
    {
        if (characters > maximum)
            throw new FrontendFailureException(code,
                $"The submission must be at most {maximum} characters before expansion.");
    }

    private static FrontendFailureException Invalid(string message) => new(FrontendErrors.InvalidRequest, message);
}

internal sealed record PreparedSubmission(
    AgentTurn Turn,
    string? TemplateName,
    int AttachmentCount);

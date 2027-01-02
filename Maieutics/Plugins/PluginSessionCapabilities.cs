using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Commands;
using Maieutics.Configuration;
using Maieutics.Execution;
using Microsoft.Extensions.AI;

namespace Maieutics.Plugins;

/// <summary>Bounded read-only session metadata and committed-turn excerpts.</summary>
internal sealed class PluginSessionCapabilities
{
    private const int DefaultMaxTurns = 6;
    private const int MaximumMaxTurns = 16;
    private const int DefaultMaxCharacters = 16_384;
    private const int MaximumMaxCharacters = 32_768;

    private readonly Func<MaieuticsAgentSessionManager?> _sessionsAccessor;
    private readonly Func<IMaieuticsModelProfileController?>? _modelProfilesAccessor;

    public PluginSessionCapabilities(
        MaieuticsAgentSessionManager sessions,
        IMaieuticsModelProfileController modelProfiles)
        : this(() => sessions, () => modelProfiles)
    {
    }

    internal PluginSessionCapabilities(
        Func<MaieuticsAgentSessionManager?> sessionsAccessor,
        Func<IMaieuticsModelProfileController?>? modelProfilesAccessor = null)
    {
        _sessionsAccessor = sessionsAccessor;
        _modelProfilesAccessor = modelProfilesAccessor;
    }

    internal JsonElement Execute(
        string pluginId,
        JsonElement payload,
        string? restrictedWorkspaceRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pluginId);
        PluginSessionRequest? request;
        try
        {
            request = payload.Deserialize(
                PluginSessionCapabilityJsonContext.Default.PluginSessionRequest);
        }
        catch (JsonException)
        {
            throw new PluginCapabilityException(
                "session_invalid_arguments", "The session.read payload is not a valid request.");
        }

        if (request is null)
            throw new PluginCapabilityException(
                "session_invalid_arguments", "The session.read payload must be an object.");
        MaieuticsAgentSessionManager? manager;
        try
        {
            manager = _sessionsAccessor();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new PluginCapabilityException(
                "session_unavailable", "The kernel session registry is not available.");
        }

        if (manager is null)
            throw new PluginCapabilityException(
                "session_unavailable", "The kernel session registry is not available.");
        var sessionId = ResolveSessionId(manager, request.SessionId);
        if (restrictedWorkspaceRoot is not null)
        {
            var sessionWorkspaceRoot = manager.GetSessionWorkspaceRoot(sessionId);
            if (sessionWorkspaceRoot is null ||
                !WorkspacePaths.Equals(sessionWorkspaceRoot, restrictedWorkspaceRoot))
                throw new PluginCapabilityException(
                    "session_forbidden",
                    "A workspace-scoped plugin can only read sessions belonging to its own workspace.");
        }
        SessionReadSnapshot? snapshot;
        try
        {
            snapshot = manager.ReadSessionSnapshot(sessionId);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new PluginCapabilityException(
                "session_unavailable", "The session snapshot could not be read.");
        }

        if (snapshot is null)
            throw new PluginCapabilityException(
                "session_not_found", $"No session matches '{sessionId}'.");
        return request.Method switch
        {
            "getMetadata" => ReadMetadata(manager, snapshot),
            "getRecentTurns" => SerializeTurns(sessionId, snapshot, request),
            _ => throw new PluginCapabilityException(
                "session_invalid_arguments", "The session.read method must be getMetadata or getRecentTurns.")
        };
    }

    private JsonElement ReadMetadata(
        MaieuticsAgentSessionManager manager,
        SessionReadSnapshot snapshot)
    {
        try
        {
            return SerializeMetadata(manager, snapshot, _modelProfilesAccessor?.Invoke());
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            throw new PluginCapabilityException(
                "session_unavailable", "The session metadata could not be read.");
        }
    }

    private static AgentSessionId ResolveSessionId(MaieuticsAgentSessionManager manager, string? requested)
    {
        if (requested is null) return manager.Id;
        if (string.IsNullOrWhiteSpace(requested) || !AgentSessionId.TryParse(requested, out var parsed))
            throw new PluginCapabilityException(
                "session_invalid_arguments", "sessionId must be a canonical 32-character session identifier.");
        return parsed;
    }

    private static JsonElement SerializeMetadata(
        MaieuticsAgentSessionManager manager,
        SessionReadSnapshot snapshot,
        IMaieuticsModelProfileController? modelProfiles)
    {
        var profile = snapshot.ProfileOverride;
        if (profile is null && snapshot.Transcript?.Turns.LastOrDefault()?.ModelIdentity is { } identity)
            profile = identity.ProfileId.Value;
        if (profile is null && modelProfiles is not null)
            profile = modelProfiles.ResolveEffectiveProfileId(null);
        var value = new PluginSessionMetadata(
            snapshot.SessionId.ToString(),
            snapshot.Title.Title ?? snapshot.Descriptor?.Title,
            manager.Titles.Mode(snapshot.Title),
            snapshot.Title.Manual,
            snapshot.Descriptor?.TurnCount ?? snapshot.Transcript?.Turns.Length ?? 0,
            profile,
            snapshot.Descriptor?.CreatedAt,
            snapshot.Descriptor?.LastActivityAt);
        return JsonSerializer.SerializeToElement(
            value, PluginSessionCapabilityJsonContext.Default.PluginSessionMetadata);
    }

    private static JsonElement SerializeTurns(
        AgentSessionId sessionId,
        SessionReadSnapshot snapshot,
        PluginSessionRequest request)
    {
        var maxTurns = request.MaxTurns ?? DefaultMaxTurns;
        if (maxTurns <= 0)
            throw new PluginCapabilityException(
                "session_invalid_arguments", "maxTurns must be a positive integer.");
        maxTurns = Math.Min(maxTurns, MaximumMaxTurns);
        var maxCharacters = request.MaxCharacters ?? DefaultMaxCharacters;
        if (maxCharacters <= 0)
            throw new PluginCapabilityException(
                "session_invalid_arguments", "maxCharacters must be a positive integer.");
        maxCharacters = Math.Min(maxCharacters, MaximumMaxCharacters);
        var turns = snapshot.Transcript?.Turns;
        if (turns is null || turns.Value.IsEmpty)
            return JsonSerializer.SerializeToElement(
                new PluginSessionTurns(sessionId.ToString(), [], false),
                PluginSessionCapabilityJsonContext.Default.PluginSessionTurns);

        var result = new List<PluginSessionTurn>();
        var remaining = maxCharacters;
        var truncated = false;
        var considered = 0;
        for (var index = turns.Value.Length - 1; index >= 0 && considered < maxTurns; index--)
        {
            considered++;
            var turn = turns.Value[index];
            var userText = turn.AuthoredInput?.Text ?? FirstText(turn.Messages, ChatRole.User);
            var assistantText = LastText(turn.Messages, ChatRole.Assistant);
            var cost = userText.Length + assistantText.Length;
            if (cost > remaining)
            {
                truncated = true;
                (userText, assistantText) = TruncateTurn(userText, assistantText, remaining);
                if (userText.Length + assistantText.Length == 0)
                    break;
            }

            remaining -= userText.Length + assistantText.Length;
            result.Add(new PluginSessionTurn(
                turn.RunId.ToString(), userText, assistantText,
                turn.Messages.LastOrDefault()?.CreatedAt));
            if (truncated || remaining <= 0) break;
        }

        if (considered < turns.Value.Length) truncated = true;
        result.Reverse();
        return JsonSerializer.SerializeToElement(
            new PluginSessionTurns(sessionId.ToString(), result.ToArray(), truncated),
            PluginSessionCapabilityJsonContext.Default.PluginSessionTurns);
    }

    private static string FirstText(IReadOnlyList<ChatMessage> messages, ChatRole role)
    {
        foreach (var message in messages)
        {
            if (message.Role != role) continue;
            if (role == ChatRole.User && (AgentTranscriptCodec.IsContinuationFeedback(message) ||
                AgentRuntimeNotifications.SourceOf(message) is not null)) continue;
            var text = string.Concat(message.Contents.OfType<TextContent>().Select(static content => content.Text));
            if (text.Length > 0) return text;
        }

        return string.Empty;
    }

    private static string LastText(IReadOnlyList<ChatMessage> messages, ChatRole role)
    {
        for (var index = messages.Count - 1; index >= 0; index--)
        {
            var message = messages[index];
            if (message.Role != role) continue;
            var text = string.Concat(message.Contents.OfType<TextContent>().Select(static content => content.Text));
            if (text.Length > 0) return text;
        }

        return string.Empty;
    }

    private static (string UserText, string AssistantText) TruncateTurn(
        string userText,
        string assistantText,
        int budget)
    {
        if (budget <= 0) return (string.Empty, string.Empty);
        var userLength = Math.Min(userText.Length, budget);
        var user = Truncate(userText, userLength);
        var remaining = budget - user.Length;
        return (user, Truncate(assistantText, remaining));
    }

    private static string Truncate(string text, int maximum)
    {
        if (maximum <= 0) return string.Empty;
        if (text.Length <= maximum) return text;
        if (maximum == 1) return "…";
        var length = maximum - 1;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        return text[..length] + "…";
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    MaxDepth = Control.ReplControlLimits.MaximumJsonDepth)]
[JsonSerializable(typeof(PluginSessionRequest))]
[JsonSerializable(typeof(PluginSessionMetadata))]
[JsonSerializable(typeof(PluginSessionTurns))]
internal sealed partial class PluginSessionCapabilityJsonContext : JsonSerializerContext;

internal sealed record PluginSessionRequest(
    string? Method = null,
    string? SessionId = null,
    int? MaxTurns = null,
    int? MaxCharacters = null);

internal sealed record PluginSessionMetadata(
    string SessionId,
    string? Title,
    string TitleMode,
    bool ManualTitle,
    int TurnCount,
    string? ModelProfile,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt);

internal sealed record PluginSessionTurn(
    string RunId,
    string UserText,
    string AssistantText,
    DateTimeOffset? CreatedAt);

internal sealed record PluginSessionTurns(
    string SessionId,
    PluginSessionTurn[] Turns,
    bool Truncated);

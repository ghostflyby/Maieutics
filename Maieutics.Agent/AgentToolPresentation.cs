using System.Text.Json;

namespace Maieutics.Agent;

/// <summary>One bounded static presentation snapshot correlated with a transcript tool call.</summary>
internal sealed record AgentToolPresentation(string TranscriptCallId, JsonElement Presentation);

/// <summary>Captured inputs of the host-owned tool presentation hook.</summary>
internal sealed record AgentToolPresentationRequest(
    AgentSessionId SessionId,
    AgentRunId RunId,
    AgentToolCallId CallId,
    string TranscriptCallId,
    string Tool,
    JsonElement Arguments,
    JsonElement Envelope);

/// <summary>Produces an optional presentation snapshot without changing the model-visible result.</summary>
internal delegate ValueTask<JsonElement?> AgentToolPresentationHook(
    AgentToolPresentationRequest request,
    CancellationToken cancellationToken);

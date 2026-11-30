using Maieutics.Execution;

namespace Maieutics.Frontend;

internal static class FrontendInputProjection
{
    internal static FrontendInputRequest Request(AgentSchemaRequest request) => new(
        request.RequestId, request.Prompt, request.Password, request.Schema, request.ServerId,
        Kind(request), request.Tool, request.Reason, request.AllowAlways, request.Scoped ? true : null);

    internal static FrontendEventFrame Event(AgentSchemaRequest request) => new(
        "input.request", RequestId: request.RequestId, Prompt: request.Prompt, Password: request.Password,
        Schema: request.Schema, ServerId: request.ServerId, Tool: request.Tool, Reason: request.Reason,
        Kind: Kind(request), AllowAlways: request.AllowAlways, Scoped: true);

    private static FrontendInputKind Kind(AgentSchemaRequest request) => request.Kind switch
    {
        "elicitation" => FrontendInputKind.Elicitation,
        "toolApproval" or "processApproval" => FrontendInputKind.Approval,
        _ => FrontendInputKind.Request,
    };
}

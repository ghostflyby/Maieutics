using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Frontend;

internal static class FrontendMediaProjection
{
    internal static FrontendEventFrame Project(FrontendEventFrame frame, bool images)
    {
        if (!images || !frame.SupportsImageDelivery || frame.Result is not { } result)
            return frame;

        var message = new ChatMessage(ChatRole.Tool, [new FunctionResultContent(frame.CallId ?? "", result)]);
        var attachments = AgentMedia.References(message)
            .Select(static image => image.MediaType is { } mime
                ? new FrontendImageAttachment(image.Sha256, image.Size, mime, $"/v1/objects/{image.Sha256}", image.Name)
                : null).OfType<FrontendImageAttachment>().ToArray();
        return attachments.Length == 0 ? frame : frame with { Images = attachments };
    }
}

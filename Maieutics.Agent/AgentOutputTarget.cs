namespace Maieutics.Agent;

/// <summary>The consumer of one run's output, independently of its input decision maker.</summary>
internal sealed record AgentOutputTarget(AgentOutputTargetKind Kind, AgentOutputMedia Media)
{
    internal static AgentOutputTarget Human(bool images, bool documents = false) => new(AgentOutputTargetKind.Human,
        AgentOutputMedia.Text | (images ? AgentOutputMedia.Image : 0) |
        (documents ? AgentOutputMedia.Document : 0));

    internal static AgentOutputTarget ParentModel(AgentModelCapabilities capabilities) => new(AgentOutputTargetKind.ParentAgent,
        AgentOutputMedia.Text | AgentOutputMedia.Structured |
        (capabilities.HasFlag(AgentModelCapabilities.ImageInput) ? AgentOutputMedia.Image : 0) |
        (capabilities.HasFlag(AgentModelCapabilities.DocumentInput) ? AgentOutputMedia.Document : 0));

    internal static AgentOutputTarget Unattended { get; } = new(AgentOutputTargetKind.Unattended,
        AgentOutputMedia.Text | AgentOutputMedia.Structured);

    internal string Instructions =>
        "Output target capabilities for this run:\n" +
        "Target: " + (Kind switch
        {
            AgentOutputTargetKind.Human => "human",
            AgentOutputTargetKind.ParentAgent => "parent agent model",
            _ => "unattended consumer"
        }) + ".\n" +
        "Text: supported.\n" +
        "Structured data: " + (Media.HasFlag(AgentOutputMedia.Structured) ? "supported" : "not supported") + ".\n" +
        "Images: " + (Media.HasFlag(AgentOutputMedia.Image) ? "supported" : "not supported") + ".\n" +
        "Documents: " + (Media.HasFlag(AgentOutputMedia.Document) ? "supported" : "not supported") + ".\n" +
        "These are the output target's capabilities, independent of your own input capability. " +
        (Media.HasFlag(AgentOutputMedia.Image)
            ? "You may use image artifacts when useful. Include their resource references and explain relevant findings in text. "
            : "Convey relevant visual information in text; the target cannot read image content. Keep resource references for retrieval. ") +
        (Media.HasFlag(AgentOutputMedia.Document)
            ? "You may use document artifacts when useful. Include their resource references and explain relevant findings in text. "
            : "Convey relevant document information in text; the target cannot read document content. Keep resource references for retrieval. ") +
        "Keep binary image or document data out of prose and JSON. Follow the output authoring instructions for presentation syntax.";
}

internal enum AgentOutputTargetKind
{
    Human,
    ParentAgent,
    Unattended
}

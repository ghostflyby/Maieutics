using System.Collections.Immutable;
using System.Text.Json.Serialization;

namespace Maieutics.Agent;

/// <summary>Original user input kept alongside the committed turn for editing and export.</summary>
internal sealed record AgentAuthoredInput(string Text, ImmutableArray<AgentAuthoredContext> Context)
{
    internal long ByteEstimate => 4L * (Text.Length + (Context.IsDefault ? 0 : Context.Sum(static item => item.CharacterCount)));
}

/// <summary>A reference selected by the author. Expanded content belongs to the transcript messages.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(AgentAuthoredPlugin), "plugin")]
[JsonDerivedType(typeof(AgentAuthoredSkill), "skill")]
[JsonDerivedType(typeof(AgentAuthoredPrompt), "prompt")]
[JsonDerivedType(typeof(AgentAuthoredObject), "object")]
internal abstract record AgentAuthoredContext
{
    internal abstract long CharacterCount { get; }
}

internal sealed record AgentAuthoredPlugin(string Provider, string Name, string Reference) : AgentAuthoredContext
{
    internal override long CharacterCount => Provider.Length + Name.Length + Reference.Length;
}

internal sealed record AgentAuthoredSkill(string Name) : AgentAuthoredContext
{
    internal override long CharacterCount => Name.Length;
}

internal sealed record AgentAuthoredPrompt(string ServerId, string Name, ImmutableDictionary<string, string> Arguments)
    : AgentAuthoredContext
{
    internal override long CharacterCount => ServerId.Length + (long)Name.Length +
        Arguments.Sum(static argument => argument.Key.Length + (long)argument.Value.Length);
}

internal sealed record AgentAuthoredObject(string Sha256, string MediaType, string Name) : AgentAuthoredContext
{
    internal override long CharacterCount => Sha256.Length + (long)MediaType.Length + Name.Length;
}

using System.Text.Json.Serialization;
using Maieutics.Agent;

namespace Maieutics.Persistence;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(AgentAuthoredInput))]
internal sealed partial class AuthoredInputJsonContext : JsonSerializerContext;

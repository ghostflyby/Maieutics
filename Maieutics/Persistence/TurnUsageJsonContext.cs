using System.Text.Json.Serialization;
using Maieutics.Agent;

namespace Maieutics.Persistence;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectNullableAnnotations = true,
    RespectRequiredConstructorParameters = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(AgentTurnUsage))]
internal sealed partial class TurnUsageJsonContext : JsonSerializerContext;

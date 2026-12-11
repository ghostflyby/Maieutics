using System.Text.Json.Serialization;
using Maieutics.Agent;

namespace Maieutics.Persistence;

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(AgentSummaryCoverage))]
internal sealed partial class SummaryCoverageJsonContext : JsonSerializerContext;

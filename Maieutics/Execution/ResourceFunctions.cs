using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Microsoft.Extensions.AI;

namespace Maieutics.Execution;

/// <summary>Model-callable tools over the virtual resource plane (ADR 0026). The
/// read entry stays <c>read_text</c> in <see cref="WorkspaceFunctions"/>; this class
/// adds discovery. Registered as built-in tools and as script tools, so Deno
/// children and plugins can enumerate the same catalog the model sees.</summary>
internal sealed class ResourceFunctions(ResourceRegistry registry)
{
    private static readonly JsonSerializerOptions SerializerOptions =
        new(ResourceJsonSerializerContext.Default.Options)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

    internal IReadOnlyList<AIFunction> Functions { get; } = BuildFunctions(registry);

    private static IReadOnlyList<AIFunction> BuildFunctions(ResourceRegistry registry) =>
        [
            AIFunctionFactory.Create(
                (Func<AIFunctionArguments, CancellationToken, ValueTask<ResourceCatalogResult>>)
                ((arguments, cancellationToken) => ListResourcesAsync(registry, arguments, cancellationToken)),
                BuiltInToolClassifications.Options(
                    "list_resources",
                    "Lists virtual resources and resource templates exposed by registered " +
                    "providers, such as MCP servers. File reads use list_directory instead.",
                    SerializerOptions))
        ];

    [Description("Lists virtual resources and resource templates from registered providers.")]
    private static async ValueTask<ResourceCatalogResult> ListResourcesAsync(
        ResourceRegistry registry,
        AIFunctionArguments arguments,
        CancellationToken cancellationToken)
    {
        try
        {
            var sessionId = WorkspaceToolCalls.TryGetSessionId(arguments) is { } text &&
                            AgentSessionId.TryParse(text, out var parsed)
                ? parsed
                : (AgentSessionId?)null;
            var resources = await registry.ListCatalogAsync(cancellationToken, sessionId).ConfigureAwait(false);
            return new ResourceCatalogResult(resources, registry.GetConflicts());
        }
        catch (ResourceException exception)
        {
            throw new AgentToolException(exception.Code, exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new AgentToolException("resource_provider_failed", exception.Message);
        }
    }
}

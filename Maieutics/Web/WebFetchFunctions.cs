using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Permissions;
using Microsoft.Extensions.AI;

namespace Maieutics.Web;

/// <summary>
///     The model-facing web tools. <c>web_fetch</c> is the provider-independent reader that is
///     attached when the active endpoint has no hosted web search; a search plugin or MCP
///     server can supply <c>web_search</c> through the normal Tool extension point and it is
///     exposed only while that producer is connected. Both surfaces are ordinary Agent
///     functions, so the approval gate and tool events see them without a parallel contract.
/// </summary>
internal sealed class WebFetchFunctions
{
    internal const string ToolName = "web_fetch";

    private static readonly JsonSerializerOptions SerializerOptions =
        new(WebFetchJsonSerializerContext.Default.Options)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        };

    private readonly WebFetchClient _client;
    private readonly PermissionPolicyAcquirer? _acquirer;

    public WebFetchFunctions(WebFetchClient client, PermissionPolicyAcquirer acquirer)
        : this(client, (PermissionPolicyAcquirer?)acquirer, allowMissingAcquirer: false)
    {
    }

    internal WebFetchFunctions(WebFetchClient client)
        : this(client, null, allowMissingAcquirer: true)
    {
    }

    private WebFetchFunctions(WebFetchClient client, PermissionPolicyAcquirer? acquirer, bool allowMissingAcquirer)
    {
        _client = client;
        _acquirer = allowMissingAcquirer ? acquirer : acquirer ?? throw new ArgumentNullException(nameof(acquirer));
        Functions =
        [
            AIFunctionFactory.Create(
                (Func<string, AIFunctionArguments, int?, CancellationToken, ValueTask<WebFetchResult>>)FetchAsync,
                BuiltInToolClassifications.Options(
                    ToolName,
                    "Fetches one public http(s) URL and returns a bounded, readable version: HTML is " +
                    "converted to Markdown with headings, links, and code blocks preserved, text is " +
                    "returned as-is, and binary responses return a safe summary instead of bytes. " +
                    "Private, loopback, link-local, site-local, multicast, and cloud-metadata " +
                    "addresses are rejected, including on redirects. The session's net permission " +
                    "must explicitly allow the target host; a default-deny or empty network policy " +
                    "makes web_fetch unavailable. Prefer web_search for discovery when that tool " +
                    "is available.",
                    SerializerOptions))
        ];
    }

    internal IReadOnlyList<AIFunction> Functions { get; }

    [Description("Fetches one public http(s) URL as bounded Markdown or text when the session net policy allows the host.")]
    private async ValueTask<WebFetchResult> FetchAsync(
        [Description("The absolute http or https URL to fetch.")]
        string url,
        AIFunctionArguments arguments,
        [Description("The maximum body characters to return. Defaults to 50000; at most 200000.")]
        int? maximumCharacters = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            throw new AgentToolException("web_fetch_invalid_arguments", "url is required and cannot be empty.");
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri))
            throw new AgentToolException("web_fetch_invalid_url", "url must be an absolute http or https URL.");

        var context = AgentToolContext.GetRequired(arguments);
        if (_acquirer is not { } acquirer)
            throw new AgentToolException(
                "web_fetch_forbidden",
                "web_fetch requires a session net permission that explicitly allows the host.");
        var policy = acquirer.Acquire(WebPermissionSurface.Baseline(acquirer.Preset), context.SessionId, PermissionScope.Web);
        return await _client.FetchAsync(
            uri,
            (target, token) =>
            {
                token.ThrowIfCancellationRequested();
                WebPermissionSurface.Enforce(policy, target);
                return ValueTask.CompletedTask;
            },
            maximumCharacters,
            cancellationToken).ConfigureAwait(false);
    }
}

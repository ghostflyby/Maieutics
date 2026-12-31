using System.Net.Http.Headers;

namespace Maieutics.Providers.OpenAI;

/// <summary>
///     Applies Azure OpenAI's authentication and API-version conventions to the requests the
///     OpenAI SDK builds. The SDK owns path construction; this handler only rewrites the header
///     and query the Azure resource expects.
/// </summary>
internal sealed class AzureOpenAiAuthHandler(
    OpenAiSourceOptions options,
    IAzureOpenAiTokenProvider? tokens) : DelegatingHandler(new ProviderHttp.PooledTransport())
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        request.Headers.Authorization = null;
        if (options.Authentication == OpenAiAuthentication.EntraId)
        {
            var token = tokens is null
                ? throw new InvalidOperationException(
                    "The Azure OpenAI source requires an Entra ID token provider for Entra ID authentication.")
                : await tokens.GetTokenAsync(cancellationToken).ConfigureAwait(false);
            request.Headers.Authorization = new AuthenticationHeaderValue(
                "Bearer",
                NormalizeToken(token));
        }
        else
        {
            request.Headers.Remove("api-key");
            request.Headers.Add("api-key", options.ApiKey);
        }

        if (options.ApiVersion is { Length: > 0 } apiVersion)
            request.RequestUri = AppendApiVersion(request.RequestUri, apiVersion);
        return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
    }

    internal static Uri AppendApiVersion(Uri? uri, string apiVersion)
    {
        ArgumentNullException.ThrowIfNull(uri);
        var builder = new UriBuilder(uri);
        var query = builder.Query.TrimStart('?');
        if (query.Length == 0)
            builder.Query = $"api-version={Uri.EscapeDataString(apiVersion)}";
        else if (!query.Contains("api-version=", StringComparison.OrdinalIgnoreCase))
            builder.Query = $"{query}&api-version={Uri.EscapeDataString(apiVersion)}";

        return builder.Uri;
    }

    internal static string NormalizeToken(string token)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(token);
        return token.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
            ? token["Bearer ".Length..].Trim()
            : token.Trim();
    }
}

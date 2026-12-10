namespace Maieutics.Providers.OpenAI;

/// <summary>How an OpenAI-flavored source authenticates. Azure OpenAI accepts an API key in
/// its own header; Entra ID uses a bearer token obtained from a host-provided hook.</summary>
internal enum OpenAiAuthentication
{
    ApiKey,

    EntraId
}

/// <summary>
///     Supplies Entra ID access tokens for an Azure OpenAI source. The executable's composition
///     root binds this seam to its credential source; the provider never acquires tokens itself.
/// </summary>
internal interface IAzureOpenAiTokenProvider
{
    /// <summary>Returns a bearer token valid for the Azure OpenAI resource.</summary>
    ValueTask<string> GetTokenAsync(CancellationToken cancellationToken);
}

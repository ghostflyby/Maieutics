using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Control;

namespace Maieutics.Providers.ChatGpt;

/// <summary>Shared protocol constants and defaults for ChatGPT subscription authentication
/// and the Codex backend Responses API.</summary>
internal static class ChatGptProtocol
{
    internal const string ProviderName = "ChatGpt";
    internal const string SecretNamespace = "chatgpt";
    internal const string DefaultAccount = "default";
    internal const string DefaultSyntheticSourceId = "chatgpt";
    internal const string DefaultSyntheticProfileId = "chatgpt";
    internal const string DefaultClientId = "app_EMoamEEZ73f0CkXaXp7hrann";
    internal const string DefaultOriginator = "codex_cli_rs";
    internal const string DefaultClientVersion = "0.999.0";

    internal static string BuildUserAgent(string? originator = null) =>
        $"{(string.IsNullOrWhiteSpace(originator) ? DefaultOriginator : originator.Trim())}/{DefaultClientVersion}";
    internal const string DefaultScope = "openid profile email offline_access";
    internal const int DefaultCallbackPort = 1455;
    internal const string DefaultCallbackPath = "/auth/callback";
    internal const string DefaultFallbackInstructions = "You are a helpful assistant.";

    internal static readonly Uri DefaultIssuer = new("https://auth.openai.com/");
    internal static readonly Uri DefaultEndpoint = new("https://chatgpt.com/backend-api/codex/");

    internal static string SyntheticSourceId(string account)
    {
        return string.Equals(account, DefaultAccount, StringComparison.OrdinalIgnoreCase)
            ? DefaultSyntheticSourceId
            : $"chatgpt-{account}";
    }
}

/// <summary>One server-ordered model discovered from the ChatGPT subscription backend.</summary>
internal sealed record ChatGptDiscoveredModel(
    string Id,
    long? ContextWindow = null,
    long? MaxOutputTokens = null,
    string? Family = null);

/// <summary>Parses and orders model entries returned by <c>/backend-api/codex/models</c>.</summary>
internal static class ChatGptModelsParser
{
    internal static IReadOnlyList<Agent.AgentModelDescriptor> ParseDescriptors(string body)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            JsonElement listElement;
            if (root.ValueKind == JsonValueKind.Object &&
                root.TryGetProperty("models", out var modelsProp) &&
                modelsProp.ValueKind == JsonValueKind.Array)
            {
                listElement = modelsProp;
            }
            else if (root.ValueKind == JsonValueKind.Object &&
                     root.TryGetProperty("data", out var dataProp) &&
                     dataProp.ValueKind == JsonValueKind.Array)
            {
                listElement = dataProp;
            }
            else
            {
                return [];
            }

            var visible = new List<(int Priority, int Index, Agent.AgentModelDescriptor Descriptor)>(listElement.GetArrayLength());
            var hiddenFallback = new List<(int Priority, int Index, Agent.AgentModelDescriptor Descriptor)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var index = 0;
            foreach (var item in listElement.EnumerateArray())
            {
                var currentIndex = index++;
                if (item.ValueKind != JsonValueKind.Object) continue;
                if (item.TryGetProperty("supported_in_api", out var supported) &&
                    supported.ValueKind == JsonValueKind.False)
                    continue;

                var isHidden = TryReadString(item, "visibility") is { } visibility &&
                               (string.Equals(visibility, "hide", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(visibility, "hidden", StringComparison.OrdinalIgnoreCase));

                var id = TryReadString(item, "slug") ?? TryReadString(item, "id");
                if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;

                var priority = item.TryGetProperty("priority", out var prioElement) &&
                               prioElement.ValueKind == JsonValueKind.Number &&
                               prioElement.TryGetInt32(out var prioValue)
                    ? prioValue
                    : int.MaxValue;

                var descriptor = new Agent.AgentModelDescriptor(
                    id,
                    ChatGptProtocol.ProviderName,
                    "ChatGPT Subscription",
                    createdAt: null,
                    contextWindow: ModelDiscoveryMetadata.ReadContextWindow(item),
                    family: TryReadString(item, "family"),
                    maxOutputTokens: ModelDiscoveryMetadata.ReadMaxOutputTokens(item),
                    inputModalities: ModelDiscoveryMetadata.ReadModalities(item, input: true),
                    outputModalities: ModelDiscoveryMetadata.ReadModalities(item, input: false),
                    generationMethods: ModelDiscoveryMetadata.ReadGenerationMethods(item));
                if (isHidden)
                    hiddenFallback.Add((priority, currentIndex, descriptor));
                else
                    visible.Add((priority, currentIndex, descriptor));
            }

            var selected = visible.Count > 0 ? visible : hiddenFallback;
            selected.Sort(static (left, right) =>
            {
                var byPriority = left.Priority.CompareTo(right.Priority);
                return byPriority != 0 ? byPriority : left.Index.CompareTo(right.Index);
            });

            return selected.Select(static entry => entry.Descriptor).ToArray();
        }
        catch (JsonException)
        {
            return [];
        }
    }

    internal static ChatGptDiscoveredModel[] ToCachedModels(IReadOnlyList<Agent.AgentModelDescriptor> descriptors) =>
        descriptors
            .Select(static model => new ChatGptDiscoveredModel(
                model.Id,
                model.ContextWindow,
                model.MaxOutputTokens,
                model.Family))
            .ToArray();

    private static string? TryReadString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

internal enum ChatGptLoginMode
{
    Pkce,
    Device
}

/// <summary>Sensitive OAuth tokens persisted exclusively in <see cref="Secrets.ISecretStore" />.</summary>
internal sealed record ChatGptTokenSecret(
    string AccessToken,
    string? RefreshToken,
    string? IdToken,
    long? ExpiresAtUnixSeconds);

/// <summary>Non-secret account metadata persisted in <c>DataRoot/credentials/chatgpt-accounts.json</c>
/// so status and UI reads never prompt the OS keychain.</summary>
internal sealed record ChatGptAccountRecord(
    string Account,
    bool SignedIn,
    bool NeedsReauth,
    string? AccountId,
    string? Email,
    string? PlanType,
    long? ExpiresAtUnixSeconds,
    long UpdatedAtUnixSeconds,
    ChatGptDiscoveredModel[]? Models = null,
    string? StorageBackend = null,
    string? CredentialRevision = null);

internal sealed record ChatGptAccountMetadataFile(
    int Version,
    Dictionary<string, ChatGptAccountRecord> Accounts);

/// <summary>Public non-secret summary exposed to commands, configuration, and frontends.</summary>
internal sealed record ChatGptAccountSummary(
    string Account,
    bool SignedIn,
    bool NeedsReauth,
    string? AccountId,
    string? Email,
    string? PlanType,
    DateTimeOffset? ExpiresAt,
    DateTimeOffset UpdatedAt,
    string StorageBackend,
    bool IsNativeProtected);

internal sealed record ChatGptResolvedToken(
    string AccessToken,
    string? AccountId,
    long Generation,
    string? CredentialRevision = null,
    long? MetadataUpdatedAtUnixSeconds = null);

internal sealed record ChatGptLoginStartResult(
    string FlowId,
    string Account,
    string Mode,
    string? AuthorizeUrl,
    string? VerificationUrl,
    string? UserCode,
    DateTimeOffset ExpiresAt);

internal sealed record ChatGptLoginFlowStatus(
    string FlowId,
    string Account,
    string Mode,
    string Status,
    string? ErrorCode,
    string? ErrorDetail,
    ChatGptAccountSummary? AccountSummary,
    DateTimeOffset ExpiresAt);

internal sealed class ChatGptAuthException(string code, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    internal string Code { get; } = code;
}

internal sealed record ChatGptOAuthTokenResponse(
    [property: JsonPropertyName("access_token")] string? AccessToken,
    [property: JsonPropertyName("refresh_token")] string? RefreshToken,
    [property: JsonPropertyName("id_token")] string? IdToken,
    [property: JsonPropertyName("expires_in")] long? ExpiresIn,
    [property: JsonPropertyName("token_type")] string? TokenType,
    [property: JsonPropertyName("error")] string? Error,
    [property: JsonPropertyName("error_description")] string? ErrorDescription);

internal sealed record ChatGptDeviceCodeRequest(
    [property: JsonPropertyName("client_id")] string ClientId);

internal sealed record ChatGptDeviceCodeResponse(
    [property: JsonPropertyName("device_auth_id")] string? DeviceAuthId,
    [property: JsonPropertyName("user_code")] string? UserCode,
    [property: JsonPropertyName("usercode")] string? LegacyUserCode,
    [property: JsonPropertyName("interval")] JsonElement Interval);

internal sealed record ChatGptDeviceTokenRequest(
    [property: JsonPropertyName("device_auth_id")] string DeviceAuthId,
    [property: JsonPropertyName("user_code")] string UserCode);

internal sealed record ChatGptDeviceTokenResponse(
    [property: JsonPropertyName("authorization_code")] string? AuthorizationCode,
    [property: JsonPropertyName("code_verifier")] string? CodeVerifier,
    [property: JsonPropertyName("code_challenge")] string? CodeChallenge);

internal sealed record ChatGptJwtClaims(
    string? AccountId,
    string? Email,
    string? PlanType,
    long? ExpiresAtUnixSeconds)
{
    internal static ChatGptJwtClaims Parse(string? accessToken, string? idToken)
    {
        var access = TryParseToken(accessToken);
        var id = TryParseToken(idToken);
        return new ChatGptJwtClaims(
            AccountId: access?.AccountId ?? id?.AccountId,
            Email: id?.Email ?? access?.Email,
            PlanType: access?.PlanType ?? id?.PlanType,
            ExpiresAtUnixSeconds: access?.ExpiresAtUnixSeconds ?? id?.ExpiresAtUnixSeconds);
    }

    private static ChatGptJwtClaims? TryParseToken(string? jwt)
    {
        if (string.IsNullOrWhiteSpace(jwt)) return null;
        var firstDot = jwt.IndexOf('.');
        if (firstDot <= 0) return null;
        var secondDot = jwt.IndexOf('.', firstDot + 1);
        if (secondDot <= firstDot + 1) return null;

        var payloadSegment = jwt[(firstDot + 1)..secondDot];
        if (payloadSegment.Length > 32_768) return null;

        byte[] bytes;
        try
        {
            var padded = payloadSegment.Replace('-', '+').Replace('_', '/');
            var mod = padded.Length % 4;
            if (mod == 2) padded += "==";
            else if (mod == 3) padded += "=";
            else if (mod == 1) return null;
            bytes = Convert.FromBase64String(padded);
        }
        catch (FormatException)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? accountId = null;
            string? planType = null;
            if (root.TryGetProperty("https://api.openai.com/auth", out var auth) &&
                auth.ValueKind == JsonValueKind.Object)
            {
                if (auth.TryGetProperty("chatgpt_account_id", out var acct) &&
                    acct.ValueKind == JsonValueKind.String)
                    accountId = acct.GetString();
                if (auth.TryGetProperty("chatgpt_plan_type", out var plan) &&
                    plan.ValueKind == JsonValueKind.String)
                    planType = plan.GetString();
            }

            string? email = null;
            if (root.TryGetProperty("https://api.openai.com/profile", out var profile) &&
                profile.ValueKind == JsonValueKind.Object &&
                profile.TryGetProperty("email", out var profileEmail) &&
                profileEmail.ValueKind == JsonValueKind.String)
            {
                email = profileEmail.GetString();
            }
            else if (root.TryGetProperty("email", out var rootEmail) &&
                     rootEmail.ValueKind == JsonValueKind.String)
            {
                email = rootEmail.GetString();
            }

            long? exp = null;
            if (root.TryGetProperty("exp", out var expElement) &&
                expElement.ValueKind == JsonValueKind.Number &&
                expElement.TryGetInt64(out var expValue))
            {
                exp = expValue;
            }

            return new ChatGptJwtClaims(accountId, email, planType, exp);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string Base64UrlEncode(ReadOnlySpan<byte> data)
    {
        return Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    internal static byte[] Utf8Bytes(string value) => Encoding.UTF8.GetBytes(value);
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    MaxDepth = ReplControlLimits.MaximumJsonDepth)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(ChatGptDiscoveredModel))]
[JsonSerializable(typeof(ChatGptDiscoveredModel[]))]
[JsonSerializable(typeof(ChatGptTokenSecret))]
[JsonSerializable(typeof(ChatGptAccountRecord))]
[JsonSerializable(typeof(ChatGptAccountMetadataFile))]
[JsonSerializable(typeof(ChatGptOAuthTokenResponse))]
[JsonSerializable(typeof(ChatGptDeviceCodeRequest))]
[JsonSerializable(typeof(ChatGptDeviceCodeResponse))]
[JsonSerializable(typeof(ChatGptDeviceTokenRequest))]
[JsonSerializable(typeof(ChatGptDeviceTokenResponse))]
internal sealed partial class ChatGptJsonContext : JsonSerializerContext;

using System.ClientModel;
using System.Text.Json;
using Maieutics.Agent;

namespace Maieutics.Providers;

/// <summary>Normalizes provider failures without copying upstream messages into frontend output.</summary>
internal static class ProviderErrors
{
    internal const int MaximumErrorBodyBytes = 64 * 1024;

    internal static AgentProviderException Normalize(Exception exception)
    {
        if (exception is AgentProviderException provider) return provider;
        if (exception is ClientResultException result)
        {
            string? code = null;
            try
            {
                if (result.GetRawResponse() is { } response && response.Content.ToMemory() is { Length: <= MaximumErrorBodyBytes } body)
                    code = ReadCode(body);
            }
            catch (InvalidOperationException)
            {
                // A disposed or unbuffered SDK response still supplies its HTTP status.
            }
            if (result.Status > 0) return FromResponse(result.Status, code, exception);
        }

        // SDK transports can wrap network failures; retain the outer exception for diagnostics.
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is HttpRequestException { StatusCode: { } status })
                return FromResponse((int)status, null, exception);
            var kind = current switch
            {
                OperationCanceledException or TimeoutException => AgentProviderFailureKind.Timeout,
                InvalidDataException or JsonException => AgentProviderFailureKind.InvalidResponse,
                HttpRequestException or IOException => AgentProviderFailureKind.Connection,
                _ => AgentProviderFailureKind.Unknown,
            };
            if (kind != AgentProviderFailureKind.Unknown) return new AgentProviderException(kind, exception);
        }
        return new AgentProviderException(exception);
    }

    internal static AgentProviderException FromResponse(int? status, string? code, Exception exception)
    {
        var kind = code switch
        {
            "invalid_api_key" or "authentication_error" or "token_expired" or "invalid_token" or
                "refresh_token_reused" or "not_signed_in" or "token_refresh_failed" or "secret_backend_mismatch"
                => AgentProviderFailureKind.Authentication,
            "permission_denied" or "permission_error" => AgentProviderFailureKind.PermissionDenied,
            "model_not_found" or "not_found_error" => AgentProviderFailureKind.NotFound,
            "context_length_exceeded" => AgentProviderFailureKind.ContextLimit,
            "rate_limit_exceeded" or "rate_limit_error" => AgentProviderFailureKind.RateLimited,
            "insufficient_quota" or "billing_hard_limit_reached" or "billing_error" or
                "usage_limit_reached" or "usage_not_included"
                => AgentProviderFailureKind.QuotaExceeded,
            "overloaded_error" or "server_error" or "api_error" => AgentProviderFailureKind.Unavailable,
            "invalid_request_error" or "unsupported_reasoning" or "unsupported_apply_patch" or
                "unsupported_prompt_caching" or "unsupported_route" or "unsupported_strict_schema"
                => AgentProviderFailureKind.InvalidRequest,
            _ => AgentProviderFailureKind.Unknown,
        };
        // Unknown codes and all free-form upstream text stay off the wire.
        if (kind == AgentProviderFailureKind.Unknown) code = null;
        if (kind == AgentProviderFailureKind.Unknown || code == "invalid_request_error")
            kind = status switch
            {
                401 => AgentProviderFailureKind.Authentication,
                403 => AgentProviderFailureKind.PermissionDenied,
                404 => AgentProviderFailureKind.NotFound,
                402 => AgentProviderFailureKind.QuotaExceeded,
                408 or 504 => AgentProviderFailureKind.Timeout,
                429 => AgentProviderFailureKind.RateLimited,
                >= 500 => AgentProviderFailureKind.Unavailable,
                >= 400 => AgentProviderFailureKind.InvalidRequest,
                _ => kind,
            };
        return new AgentProviderException(kind, exception, status, code);
    }

    internal static string? ReadCode(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var document = JsonDocument.Parse(body, new JsonDocumentOptions { MaxDepth = 16 });
            return ReadCode(document.RootElement);
        }
        catch (JsonException)
        {
            return null; // HTML proxy errors and malformed bodies still classify by HTTP status.
        }
    }

    private static bool IsToolStrictParameter(string name)
    {
        if (!name.StartsWith("tools[", StringComparison.Ordinal)) return false;
        var end = name.IndexOf(']');
        return end > 6 && !name.AsSpan(6, end - 6).ContainsAnyExceptInRange('0', '9') &&
               name[(end + 1)..] is ".strict" or ".function.strict";
    }

    internal static string? ReadCode(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object) root = error;
        if (root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String)
        {
            var reason = message.GetString()?.Trim();
            if (root.TryGetProperty("type", out var category) && category.ValueKind == JsonValueKind.String && category.ValueEquals("invalid_request_error"))
            {
                if (reason is "thinking: Extra inputs are not permitted" or "thinking is not supported for this model")
                    return "unsupported_reasoning";
                if (reason is "cache_control: Extra inputs are not permitted" or "prompt caching is not supported for this model")
                    return "unsupported_prompt_caching";
            }
            if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String &&
                status.ValueEquals("INVALID_ARGUMENT") &&
                reason is "Thinking is not supported for this model." or
                    "Invalid JSON payload received. Unknown name \"thinkingConfig\" at 'generation_config': Cannot find field.")
                return "unsupported_reasoning";
        }
        if (root.TryGetProperty("detail", out var detailElement) && detailElement.ValueKind == JsonValueKind.String)
        {
            var detail = detailElement.GetString()?.Trim();
            if (!string.IsNullOrEmpty(detail))
            {
                if (detail.Contains("reasoning", StringComparison.OrdinalIgnoreCase) &&
                    (detail.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                     detail.Contains("not supported", StringComparison.OrdinalIgnoreCase)))
                    return "unsupported_reasoning";
                if (detail.Contains("apply_patch", StringComparison.OrdinalIgnoreCase) &&
                    (detail.Contains("unsupported", StringComparison.OrdinalIgnoreCase) ||
                     detail.Contains("not supported", StringComparison.OrdinalIgnoreCase)))
                    return "unsupported_apply_patch";
            }
        }
        if (root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String)
        {
            var value = code.GetString();
            if (value is "route_not_found" or "unsupported_endpoint") return "unsupported_route";
            if (value is "unsupported_parameter" or "unknown_parameter" &&
                root.TryGetProperty("param", out var parameter) && parameter.ValueKind == JsonValueKind.String)
                return parameter.GetString() switch
                {
                    "reasoning" or "reasoning.effort" or "reasoning.summary" or "reasoning_effort" or
                        "thinking" or "thinkingConfig" => "unsupported_reasoning",
                    "apply_patch" or "tools.apply_patch" => "unsupported_apply_patch",
                    "cache_control" => "unsupported_prompt_caching",
                    "strict" or "tools.function.strict"
                        => "unsupported_strict_schema",
                    { } name when IsToolStrictParameter(name) => "unsupported_strict_schema",
                    _ => value
                };
            return value;
        }
        return root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            ? type.GetString() : null;
    }
}

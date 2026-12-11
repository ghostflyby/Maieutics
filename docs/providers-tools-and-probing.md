# Model Providers, Built-In Tools & Capability Probing

This document maps the current state of model providers and provider-specific built-in tools, specifies immediate correctness fixes, and defines the target architecture for multi-provider expansion and runtime source probing.

## 1. Current Provider & Built-In Tool Matrix

Four `IConfiguredChatClientFactory` implementations exist (`OpenAiChatClientFactory`, `AnthropicChatClientFactory`, `GeminiChatClientFactory`, and `PluginModelProviderFactory`). Key gaps and regressions identified in the codebase:

| Capability / Built-In Tool     | OpenAI Responses                                             | OpenAI ChatCompletions            | Anthropic Messages                           | OpenAI-Compatible Gateways                 | Gemini / Azure OpenAI                                            |
| ------------------------------ | ------------------------------------------------------------ | --------------------------------- | -------------------------------------------- | ------------------------------------------ | ---------------------------------------------------------------- |
| Streaming + Function Calling   | Implemented                                                  | Implemented                       | Implemented (NativeAOT HTTP/SSE)             | Implemented                                | Implemented (NativeAOT REST/SSE; Azure over the OpenAI adapters) |
| Model Discovery (`/v1/models`) | Manual (`%model available`)                                  | Manual                            | Manual                                       | Manual                                     | Implemented (`/v1beta/models`; Azure deployments are configured) |
| Hosted `WebSearch`             | Default on `api.openai.com`                                  | Missing                           | `web_search_20250305` + citations            | Off unless configured                      | `googleSearch` grounding + citations                             |
| Native `apply_patch`           | **Unconditionally attached** (bypasses `CapabilityRegistry`) | Hidden (`write_text`/`edit_text`) | Hidden (`write_text`/`edit_text`)            | **Breaks incompatible Responses gateways** | Missing                                                          |
| Local `Shell` (`terminal_*`)   | **Bug: omitted from defaults**                               | **Bug: omitted from defaults**    | **Bug: omitted from defaults**               | Manual `Endpoints` only                    | Missing                                                          |
| Native `ImageInput`            | Implemented                                                  | Implemented                       | Implemented                                  | Manual `Endpoints` only                    | Implemented (inline image/PDF parts)                             |
| Reasoning / Thinking           | Boolean summary only; stripped on persistence                | Not supported                     | Implemented (`thinking` / `signature_delta`) | Missing                                    | Implemented (`thinkingConfig`; Azure over OpenAI)                |
| Prompt Caching                 | Missing                                                      | Missing                           | Implemented (`cache_control` & cache tokens) | Missing                                    | Cached-content token accounting (`cachedContent`)                |
| `MaxOutputTokens` / Sampling   | Profile controls                                             | Profile controls                  | Profile controls (default 8192)              | Profile controls                           | Profile controls (Gemini default 8192)                           |
| Document / PDF input           | Missing                                                      | Missing                           | Implemented (`application/pdf`)              | Missing                                    | Implemented (inline PDF)                                         |
| Local `WebFetch` fallback      | When no hosted `WebSearch`                                   | When no hosted `WebSearch`        | When no hosted `WebSearch`                   | When no hosted `WebSearch`                 | When no hosted `WebSearch`                                       |

### Local web fallback

`HostedToolCatalog` still maps only provider-hosted `WebSearch`. A run without that hosted capability receives the built-in `web_fetch` function instead: each redirect hop is re-authorized and re-resolved, private and metadata addresses are rejected, the connection is pinned to the validated address, and the decoded body is bounded before HTML-to-Markdown extraction. A plugin or MCP tool named `web_search` is the search fallback while it is connected; it is removed when the endpoint hosts `WebSearch` so the model never sees duplicate search tools. Because `web_fetch` is local egress, it requires an explicit `net` grant (`AllowAll` or a matching host allowlist); an empty network policy denies the call.

The Web and VS Code tool rows display the response media type and distinguish byte truncation from extracted-text truncation.

## 2. Immediate Fixes on Existing Providers

1. **Fix `CapabilityRegistry.BuiltInVendors` & `FormatCapabilities`**:
   - Add `"ImageInput"` to `BuiltInVendors["api.openai.com"]` and `BuiltInVendors["api.anthropic.com"]`.
   - Separate local kernel capabilities (such as `"Shell"` / `terminal_*`) from remote vendor capabilities—or include `"Shell"` cleanly by default—so local terminal tools are no longer silently hidden on default profiles.
2. **Gate `ResponsesApplyPatchChatClient` on `CapabilityRegistry`**:
   - Only attach `ResponsesApplyPatchChatClient` and hide `write_text`/`edit_text` when resolved capabilities include `"ApplyPatch"`, preventing Responses-flavor compatible gateways from failing on unrecognized `apply_patch` wire items.
3. **Complete `AnthropicMessagesChatClient` for modern Claude models**:
   - Make `MaxOutputTokens` configurable per source/profile (raising the default above 4096).
   - Add `thinking` budget / effort configuration, handle `thinking_delta` + `signature_delta` + redacted thinking blocks, and preserve signed thinking blocks across persisted multi-turn replay.
   - Add prompt caching (`cache_control` breakpoints on system instructions, tool definitions, and recent turn boundary) and extract `cache_creation_input_tokens` / `cache_read_input_tokens` into `UsageDetails`.
   - Support PDF (`application/pdf`) document content blocks alongside images.
   - Replace the manual SSE line reader with BCL `System.Net.ServerSentEvents.SseParser` and pool `SocketsHttpHandler` instances instead of allocating `new HttpClient()` per client.
4. **Complete OpenAI Responses & ChatCompletions controls**:
   - Expose `reasoning.effort` and `max_output_tokens` on profiles.
   - Persist `TextReasoningContent` (or encrypted reasoning items where applicable) cleanly in `AgentTranscriptCodec`.
   - Extract cached input tokens and reasoning tokens into `UsageDetails`.
   - Generalize `BuiltinToolCallLimitChatClient` beyond `WebSearchToolCallContent` so future hosted tools share one bounded call-cap policy.
5. **Expand hosted tools where valuable**:
   - Wire provider-native hosted tools cleanly through `HostedToolCatalog` (e.g., Anthropic `web_fetch` / `code_execution`, OpenAI `code_interpreter` / `file_search`), gated explicitly by per-profile capability opt-in and call limits.

## 3. First-Class Provider Expansion & Plugin Model Providers

1. **Google Gemini (`GeminiChatClientFactory`)** — NativeAOT-safe REST + `SseParser` streaming over
   `generateContent`, with function calling, inline image/PDF parts, `thinkingConfig` budgets or
   levels, cached-content references and token accounting, `googleSearch` grounding with citations,
   and `/v1beta/models` discovery. The provider name is `Google`; the default endpoint is
   `https://generativelanguage.googleapis.com/`.
2. **Azure OpenAI** — `OpenAiChatClientFactory` accepts `Deployment`, `ApiVersion`, and
   `Authentication` (`ApiKey` or `EntraId`). The deployment URL is
   `{endpoint}/openai/deployments/{deployment}/`, every request carries `api-version`, API-key
   authentication sends the `api-key` header, and Entra ID obtains a bearer token from the
   host-registered `IAzureOpenAiTokenProvider` seam. That seam intentionally has no default
   binding in this repository: the executable registers no credential acquisition, so a host
   chooses `Azure.Identity`, CLI, managed identity, or another token source without adding that
   dependency to the provider. The same options work for Azure-compatible gateways. Azure
   deployments are configured explicitly; the data plane exposes no model catalog.
3. **Plugin-contributed model providers** (see
   [Plugin Architecture](plugin-architecture-and-frontend-isolation.md)):
   - **Tier 1 (Declarative + Dynamic Auth Hook)** — a plugin declares a provider under
     `extensions.ModelProvider`; C# executes the HTTP/SSE protocol directly, with no per-token JS
     hop and no worker network grant. The declaration carries a protocol flavor
     (`openai-chat`, `openai-responses`, `anthropic-messages`, `gemini`, or `worker`), endpoint,
     auth metadata (`bearer`, `header`, `api-key`, or `resolve-auth`), capability hints, an optional
     declared model list, and an optional custom discovery mapping. `resolve-auth` names a
     `ModelProviderAuth` worker export that returns a token; the kernel caches it until shortly
     before expiry.
   - **Tier 2 (Scriptable Streaming Provider)** — an approved plugin with a `net` grant exports a
     `ChatProvider` (use `defineChatProvider`). The kernel pulls canonical `text`, `reasoning`,
     `tool_call`, `usage`, and `finish` chunks through the existing extension-call transport, so the
     worker owns the wire protocol and the kernel still records the normal transcript.

   A plugin provider is exposed as a synthetic source after the plugin set loads, so its models are
   reachable through discovery and `@source/model` selectors. To give it configured profiles,
   declare a source with `Provider: "Plugin"` and `ProviderId: "<pluginId>/<providerId>"`, optionally
   overriding `Endpoint` and `ApiKey`.

   ```json
   {
     "extensions": {
       "ModelProvider": [
         {
           "id": "acme",
           "protocol": "openai-chat",
           "endpoint": "https://gateway.example/v1/",
           "auth": { "type": "resolve-auth", "export": "resolveAuth" },
           "capabilities": ["ImageInput", "DocumentInput"],
           "discovery": { "path": "models", "items": "data", "id": "id" }
         }
       ]
     }
   }
   ```

## 4. Three-Tier Source & Capability Probing Model

Today, no runtime capability probing exists: `%model available` runs `GET /v1/models` reading only `{id, owned_by, created}`, and unknown gateways default to empty capabilities.

Replace static guesswork with a **three-tier capability resolution & probing pipeline**:

### Tier 1 — Authoritative Static & Declarative Metadata

- Built-in vendor catalogs (`api.openai.com`, `api.anthropic.com`, `generativelanguage.googleapis.com`, Azure OpenAI) and plugin-declared provider manifests provide accurate baseline capabilities.
- Explicit user overrides in `maieutics.json` (`Endpoints` / `Vendors`) always win.

### Tier 2 — Metadata-Rich Discovery & On-Demand Endpoint Probing

- **Rich model discovery**: Parse extended model metadata when returned by `/v1/models` or `/v1beta/models` (context window, max output tokens, input modalities, supported generation methods — common on Gemini, OpenRouter, LiteLLM, vLLM, and Ollama).
- **GUI & API discovery trigger**: Add `POST /v1/model/sources/{sourceId}/discover` and `POST /v1/model/sources/{sourceId}/probe` so users can refresh models and probe a custom gateway from Web UI and VS Code (not just `%model available`).
- **On-demand lightweight endpoint probe**:
  - Triggered explicitly by the user (or once when adding a new unverified custom endpoint), never silently spamming external paid endpoints on every startup.
  - Tests minimal cheap requests (e.g., `max_output_tokens: 1` or schema validation probes) to detect:
    1. Supported wire flavor (`Responses` vs `ChatCompletions`)
    2. Function calling & strict JSON Schema tool support
    3. Native `apply_patch` item support (on Responses endpoints)
    4. Image input (`ImageInput`) and reasoning/thinking parameter support
  - Persists probe results with endpoint URL + model ID + timestamp in `<DataRoot>/endpoint-probes.json` (TTL-bound, inspectable and clearable from GUI).

### Tier 3 — Runtime Graceful Degradation

- When an active run encounters a deterministic capability rejection from an endpoint (e.g., HTTP 400 indicating `apply_patch` tool type unsupported, `reasoning` parameter rejected, or `Responses` route returning 404/405):
  - Record a scoped negative capability entry in the probe cache for that `(endpoint, model)` pair.
  - Automatically downgrade and retry once on the safe fallback path when safe to do so (for example, falling back from Responses `apply_patch` to standard `write_text` / `edit_text`), surfacing a concise non-fatal diagnostic notice to the user.

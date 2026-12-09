# Model Providers, Built-In Tools & Capability Probing

This document maps the current state of model providers and provider-specific built-in tools, specifies immediate correctness fixes, and defines the target architecture for multi-provider expansion and runtime source probing.

## 1. Current Provider & Built-In Tool Matrix

Only two `IConfiguredChatClientFactory` implementations exist today (`OpenAiChatClientFactory` and `AnthropicChatClientFactory`). Key gaps and regressions identified in the codebase:

| Capability / Built-In Tool | OpenAI Responses | OpenAI ChatCompletions | Anthropic Messages | OpenAI-Compatible Gateways | Gemini / Azure |
|---|---|---|---|---|---|
| Streaming + Function Calling | Implemented | Implemented | Implemented (NativeAOT HTTP/SSE) | Implemented | Missing |
| Model Discovery (`/v1/models`) | Manual (`%model available`) | Manual | Manual | Manual | Missing |
| Hosted `WebSearch` | Default on `api.openai.com` | Missing | `web_search_20250305` + citations | Off unless configured | Missing |
| Native `apply_patch` | **Unconditionally attached** (bypasses `CapabilityRegistry`) | Hidden (`write_text`/`edit_text`) | Hidden (`write_text`/`edit_text`) | **Breaks incompatible Responses gateways** | Missing |
| Local `Shell` (`terminal_*`) | **Bug: omitted from defaults** | **Bug: omitted from defaults** | **Bug: omitted from defaults** | Manual `Endpoints` only | Missing |
| Native `ImageInput` | **Bug: omitted from `BuiltInVendors`** | **Bug: omitted from `BuiltInVendors`** | **Bug: omitted from `BuiltInVendors`** | Manual `Endpoints` only | Missing |
| Reasoning / Thinking | Boolean summary only; stripped on persistence | Not supported | **Missing** (`thinking` / `signature_delta`) | Missing | Missing |
| Prompt Caching | Missing | Missing | **Missing** (`cache_control` & cache tokens) | Missing | Missing |
| `MaxOutputTokens` / Sampling | Not exposed | Not exposed | **Hardcoded `4096`** | Not exposed | Missing |
| Document / PDF input | Missing | Missing | Rejected (`NotSupportedException`) | Missing | Missing |
| Hosted `CodeInterpreter` / `FileSearch` / `WebFetch` | Declared names only (`HostedToolCatalog` ignores them) | Missing | Missing | Missing | Missing |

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

1. **Built-in NativeAOT providers to add in C#**:
   - **Google Gemini (`GeminiChatClientFactory`)**: NativeAOT-safe REST + `SseParser` streaming client supporting function calling, multimodal image/PDF input, thinking config, cached content tokens, `googleSearch` grounding, and `/v1beta/models` discovery.
   - **Azure OpenAI**: Support deployment-based endpoint URLs, `api-version`, `api-key` header, and Entra ID token hook over `OpenAiChatClientFactory`.
2. **Plugin-contributed Model Providers** (see [Plugin Architecture](plugin-architecture-and-frontend-isolation.md)):
   - **Tier 1 (Declarative + Dynamic Auth Hook)**: Plugins declare protocol flavor, endpoint, auth env/header or `resolveAuth` hook, capability hints, and custom discovery mapping while C# executes streaming HTTP/SSE directly.
   - **Tier 2 (Scriptable Streaming Provider)**: Optional worker-backed provider streaming canonical chunks for non-standard protocols or custom routers.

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

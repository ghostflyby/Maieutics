# Model Providers, Built-In Tools and Capability Probing

Profiles select a provider, model, output ceiling and reasoning settings. The CLI, Web and VS Code
use the same source catalog. Streaming adapters share pooled HTTP transports and parse SSE events
with bounded, cancellation-aware readers. The native executable uses source-generated JSON for
protocol and persisted data.

## Provider behavior

| Provider | Model selection | Inputs and generation controls |
| --- | --- | --- |
| OpenAI Responses | `/v1/models` | Images, PDF documents, reasoning effort and optional summaries, `max_output_tokens` |
| OpenAI Chat Completions | `/v1/models` | Images, PDF documents, reasoning effort, `max_completion_tokens` |
| Anthropic Messages | `/v1/models` | Image and PDF blocks, thinking budget or adaptive effort, output ceiling of 8192 tokens by default |
| Google Gemini | `/v1beta/models` | Inline images and PDFs, thinking budget or level, cached content and output ceiling |
| Azure OpenAI | Explicit deployment | Controls of the configured OpenAI wire format |
| Compatible gateways | Configured source or remote listing | Capabilities of the selected format and endpoint |

Provider-private reasoning stays in the private transcript for compatible replay. This includes
OpenAI reasoning text or encrypted items and Anthropic signed and redacted thinking blocks.
Public messages, exports and ordinary events exclude these items. A requested public reasoning
summary has its own presentation channel. Usage separates cached input and reasoning tokens.
Anthropic cache breakpoints apply to system instructions, tool definitions and the recent turn
boundary. Usage includes cache creation and cache reads.

## Built-in tools and local fallback

The local `Shell` capability exposes terminal functions on function-capable sources. A vendor
declaration can withhold it. Media input requires a matching capability and wire format.
Responses advertises native `apply_patch` when the resolved profile includes `ApplyPatch`.
Other editing paths use the ordinary `write_text` and `edit_text` functions.

`HostedToolCatalog` selects hosted tools by provider, profile and endpoint policy. Hosted calls
share a per-turn ceiling across tool kinds. OpenAI Responses supports search, code interpreter
and file search. Anthropic supports web search with citations, web fetch and code execution.
Gemini uses Google Search grounding. Execution and file access require explicit profile opt-in.

A connected plugin or MCP `web_search` provides search when hosted search is unavailable.
Hosted search suppresses duplicate search functions. Local `web_fetch` requires network access
under the active permission policy. Each redirect receives a fresh authorization and address
check. The connection uses the validated address, excludes private and metadata destinations
and bounds the decoded response before extracting Markdown.

### Hosted tool selection

`EnableCodeInterpreter` opts a profile into OpenAI code interpreter or Anthropic code execution.
`EnableWebFetch` selects Anthropic web fetch. `FileSearchVectorStoreId` selects the OpenAI vector
store for file search. These settings require a compatible wire format and endpoint capability.
Web search, web fetch and execution each have a single visible declaration.
Declarative Anthropic sources use the native Messages adapter. Scripted worker sources
receive function declarations and retain local fetch under the session network policy.

`MaxBuiltinToolCalls` bounds distinct provider calls across model iterations. Responses receives
`max_tool_calls` and Anthropic search and fetch receive `max_uses`. The runtime counts reported
calls and stops a turn that exceeds its ceiling. Repeated updates for a single call count once.
For providers without native limits, accounting occurs when the provider reports usage.
A response can include several completed calls before the runtime enforces the turn limit.
Gemini grounding queries and their citations accompany the answer.

Local fetch allows five redirects, a 20-second overall deadline and a 2 MiB decoded body. Text
defaults to 50,000 characters with a maximum of 200,000. Binary responses provide a summary.
Web and VS Code show the media type and distinguish byte and text truncation alongside the
tool's running or error state.

## Provider sources

1. **Google Gemini (`GeminiChatClientFactory`)** — NativeAOT-safe REST + `SseParser` streaming over
   `generateContent`, with function calling, inline image/PDF parts, `thinkingConfig` budgets or
   levels, cached-content references and token accounting, `googleSearch` grounding with citations,
   and `/v1beta/models` discovery. The provider name is `Google`; the default endpoint is
   `https://generativelanguage.googleapis.com/`.
2. **Azure OpenAI** — `OpenAiChatClientFactory` accepts `Deployment`, `ApiVersion`, and
   `Authentication` (`ApiKey` or `EntraId`). The deployment URL is
   `{endpoint}/openai/deployments/{deployment}/`, every request carries `api-version`, API-key
   authentication sends the `api-key` header, and Entra ID obtains a bearer token from the
   host-registered `IAzureOpenAiTokenProvider` seam. The host chooses `Azure.Identity`, CLI, managed identity, or another token source without adding that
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

## Discovery and capability resolution

Explicit endpoint and vendor settings in `maieutics.json` take precedence. Trusted vendor catalogs
and plugin declarations supply defaults. For unknown gateways, model metadata and successful
probes can enable compatible inputs and tools within the wire format's capabilities. Missing
metadata leaves the profile usable. Automatic profiles retain the selected model's context window.

`%model available` and `POST /v1/model/sources/{sourceId}/discover` return the model identifier,
owner, context window, maximum output tokens, input and output modalities and generation methods
when supplied. Web Settings and the VS Code **Refresh Model Discovery** command refresh the list.

`POST /v1/model/sources/{sourceId}/probe` runs small requests on explicit demand or during
user-initiated validation of a new endpoint. It checks Responses and Chat Completions routes,
function calling, strict tool schemas, native patch support, images, reasoning and prompt caching.
Web Settings and **Manage Model Endpoint Probes** in VS Code display and clear the cached results.
`<DataRoot>/endpoint-probes.json` stores results by endpoint and model with timestamps and a
24-hour lifetime. Credentials and upstream error text stay out of the cache.

A deterministic rejection identifies the affected route or feature. The client may retry once
before any streamed output or side effect, with a user-visible notice. It can switch wire formats,
use ordinary edit functions, relax strict tool declarations or omit rejected reasoning and cache
parameters. A successful strict-schema probe enables strict declarations on the OpenAI wire copy.
Each rejection expires independently. An explicit probe that verifies a rejected capability
clears that rejection for the endpoint and model. The cache retains up to 512 pairs. Authentication failures, rate limits, unknown
models and generic request errors propagate without recording a capability rejection.

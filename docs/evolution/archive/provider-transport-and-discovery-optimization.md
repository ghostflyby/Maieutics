# Provider Transport, Discovery, and Decorator Stack Optimization

> **Archived status**: Completed on `perf/provider-transport`. Implemented shared `ProviderHttp` pooling with `PooledConnectionLifetime` (including `EndpointProbeHttp`), `OwnedHttpClientChatClient` disposal for Azure and ChatGPT clients, `CapabilityDegradationChatClient` fallback disposal, reference-counted disposable `IConfiguredChatClientSource` retirement, `ResponsesApplyPatchChatClient` index-slicing/`JsonDocument`/null-forgiving/streaming fixes, streaming `ChatGptAuthTransportHandler` JSON normalization, zero-copy Anthropic/Gemini request bodies and linear `MergeAssistantText`, stamp-cached `ChatGptAccountMetadataStore`, parallel `GetDiscoveredModelsAsync`, and dictionary lookups for `snapshot.Profiles`. Follow-ups intentionally deferred: consolidating shared factory probe/secret helpers, slimming `BuiltinToolCallLimitChatClient`, and moving cached ChatGPT metadata lookups outside `MaieuticsModelCatalog._gate`.

## Context and Scope

`Maieutics/Providers/` and the model-discovery layer of `Maieutics/Configuration/MaieuticsModelCatalog.cs` own outbound HTTP transport, authentication handlers, model discovery, endpoint capability probing, and the `IChatClient` decorator stack for OpenAI/Azure, Anthropic, Gemini, ChatGPT subscription, and plugin model providers.

Audit of this boundary revealed concrete resource leaks, correctness issues, unnecessary LOH allocations on every provider request, and redundant layering:

- Several provider paths leak `HttpClient` / `SocketsHttpHandler` instances, leave fallback `IChatClient` instances undisposed, allocate short-lived `HttpClient`s on discovery/probing, or omit `PooledConnectionLifetime` on static handlers (causing stale DNS in a long-lived single-process host).
- `ChatGptAuthTransportHandler` parses the entire `/responses` body (including multi-MB `input` arrays and base64 media) into a mutable `JsonNode` DOM and round-trips through a UTF-16 string on every request.
- `ChatGptAccountMetadataStore` performs uncached `File.ReadAllBytes` + JSON deserialization on every call, including inside `MaieuticsModelCatalog._gate`, and `GetDiscoveredModelsAsync` awaits provider discovery sequentially instead of concurrently.
- `ResponsesApplyPatchChatClient` leaks undisposed `JsonDocument` instances, uses the prohibited null-forgiving operator (`!`), and contains an index-slicing bug in `ConvertInboundContents`.
- `AnthropicMessagesChatClient` and `GeminiChatClient` copy full serialized request buffers with `.ToArray()`, and `AnthropicMessagesChatClient.MergeAssistantText` concatenates text and annotations in `O(T^2)`.
- Built-in tool call budget enforcement (`AgentBuiltinToolBudget`) is duplicated across `RecordingChatClient` and 3 provider clients, and 5 provider factories duplicate HTTP probe/discovery/secret-binding boilerplate.

### Exclusive Ownership Domain

- `Maieutics/Providers/` (all subdirectories: `OpenAI/`, `Anthropic/`, `Gemini/`, `ChatGpt/`, `Plugins/`, `Probing/`, and shared decorator/error/SSE files)
- Discovery & ChatGPT metadata caching paths in `Maieutics/Configuration/MaieuticsModelCatalog.cs`

---

## Design and Implementation Specifications

### 1. Fix `HttpClient` / Handler Ownership, Disposal, and DNS Refresh

- **Targets**:
  - `Maieutics/Providers/OpenAI/OpenAiChatClientFactory.cs` (`CreateAzureTransport`, static discovery client, `OwnedHttpClientChatClient`)
  - `Maieutics/Providers/CapabilityDegradationChatClient.cs` (`Dispose`)
  - `Maieutics/Providers/ChatGpt/ChatGptChatClientFactory.cs` (`GetAvailableModelsAsync`, `ProbeAsync`) & `ChatGptAuthTransportHandler.cs`
  - `Maieutics/Providers/Anthropic/AnthropicChatClientFactory.cs` (`AnthropicSource._httpClient`, static client)
  - `Maieutics/Providers/Gemini/GeminiChatClientFactory.cs` (`GeminiSource._httpClient`, static client)
  - `Maieutics/Providers/Plugins/PluginModelProviderFactory.cs` (`PluginModelProviderSource._requestClient`)
  - `Maieutics/Providers/Probing/EndpointProbeHttp.cs`
  - `Maieutics/Providers/IConfiguredChatClientFactory.cs` (`IConfiguredChatClientSource`)
- **Target design**:
  - **Shared pooled primary handler**: Introduce a shared provider HTTP handler factory in `Maieutics/Providers/` creating `SocketsHttpHandler` configured with `PooledConnectionLifetime = TimeSpan.FromMinutes(2)` (or `5` minutes) and `ConnectTimeout = TimeSpan.FromSeconds(10)`, eliminating stale DNS in long-lived hosts and avoiding 4 redundant static `HttpClient` pools.
  - **Fix Azure `HttpClient` leak**: In `OpenAiChatClientFactory.Create`, when `CreateAzureTransport()` constructs a per-client `HttpClient` wrapping `AzureOpenAiAuthHandler`, wrap the resulting `IChatClient` in `OwnedHttpClientChatClient` (or route auth through a long-lived `SocketsHttpHandler` owned by the source and disposed with the generation) so every Azure profile reload/override disposes its `HttpClient` cleanly.
  - **Fix `CapabilityDegradationChatClient.Dispose()`**: Dispose `flavorFallback` (if non-null and distinct from `inner`) in `Dispose()` inside a `try/finally` so both `inner` and `flavorFallback` are released when a provider generation retires.
  - **Eliminate short-lived `HttpClient` allocations in ChatGPT discovery/probing**: Reuse a long-lived `HttpMessageInvoker` / `HttpClient` backed by the shared `SocketsHttpHandler` (and a delegating `ChatGptAuthTransportHandler` instance owned by `ChatGptChatClientFactory` or per-source generation) for `GetAvailableModelsAsync` and `ProbeAsync` rather than constructing a new `HttpClientHandler` + `HttpClient` per call.
  - **Make `IConfiguredChatClientSource` extend `IDisposable`**: Implement `Dispose()` on `AnthropicSource`, `GeminiSource`, `OpenAiSource`, `ChatGptSource`, and `PluginModelProviderSource` so per-source `HttpClient`s and auth handlers are deterministically disposed when `MaieuticsModelCatalog` retires an old provider generation (only after its last run lease completes).

### 2. Fix `ResponsesApplyPatchChatClient` Correctness, `JsonDocument` Leaks, and Allocations

- **Target**: `Maieutics/Providers/OpenAI/ResponsesApplyPatchChatClient.cs` (`ConvertInboundContents`, `ConvertInboundCall`, `ReadCallItem`).
- **Current defects**:
  - `ConvertInboundContents` (L189–203) initializes `for (var index = contents.Count - converted.Count; ...)` when lazily copying untouched items, which uses the wrong index when a non-patch content follows a converted patch call and duplicates earlier elements.
  - `ConvertInboundCall` (L222) and `ReadCallItem` (L289) parse `JsonDocument` without disposing it, leaking `ArrayPool<byte>` buffers to GC.
  - `ReadCallItem` re-parses `operationJson.GetRawText()`, wraps in a `Dictionary`, writes to `MemoryStream`, calls `.ToArray()`, and runs `ModelReaderWriter.Read` on every iteration for every historical `apply_patch` call.
  - Lines 210, 217, 222 use `!` (prohibited by `AGENTS.md`).
- **Target design**:
  - Fix the lazy-copy loop in `ConvertInboundContents` to copy `[0..i)` when `converted` is first allocated at index `i`, then append each converted or passthrough item sequentially.
  - Wrap all `JsonDocument` instances in `using` and remove every `!` operator using explicit pattern matching / null checks.
  - Build the `ApplyPatch` JSON directly with `Utf8JsonWriter` into a reusable/stack `ArrayBufferWriter<byte>` and pass `BinaryData.FromBytes(writerBuffer.WrittenMemory)` to `ModelReaderWriter.Read`, eliminating intermediate `Dictionary`, `MemoryStream`, and `.ToArray()` allocations.

### 3. Streaming JSON Normalization in `ChatGptAuthTransportHandler`

- **Target**: `Maieutics/Providers/ChatGpt/ChatGptAuthTransportHandler.cs` (`SendAsync`, `NormalizeResponsesPayload`).
- **Current behavior**: Reads the entire `/responses` POST body into `byte[]`, parses the entire document (including multi-MB `input` conversation history and base64 images) into a mutable `JsonNode`, calls `root.ToJsonString()` (allocating a giant UTF-16 string), and calls `Encoding.UTF8.GetBytes(...)` (3–4× peak LOH memory).
- **Target design**:
  - Parse the UTF-8 payload using `using var document = JsonDocument.Parse(payload)` and write directly to a `PooledByteBufferWriter` / `ArrayBufferWriter<byte>` using `Utf8JsonWriter`.
  - Stream top-level properties:
    - Skip any property in `UnsupportedResponsesFields`.
    - For untouched heavy subtrees (`"input"`, `"metadata"`, etc.), call `property.WriteTo(writer)` directly (raw byte copy without allocating `JsonNode` wrappers).
    - Apply the exact normalization rules for `store` (`false`), `stream` (`true`), `instructions` fallback, `reasoning.summary`, `tools`/`tool_choice`, and `include` (`reasoning.encrypted_content`).
  - Wrap the output bytes in `ReadOnlyMemoryContent` (avoiding UTF-16 string conversion and extra `byte[]` copies).

### 4. Zero-Copy Request Bodies and Linear Text Merge in Anthropic and Gemini Clients

- **Targets**:
  - `Maieutics/Providers/Anthropic/AnthropicMessagesChatClient.cs` (`CreateRequestBody`, `MergeAssistantText`)
  - `Maieutics/Providers/Gemini/GeminiChatClient.cs` (`CreateRequestBody`)
- **Target design**:
  - Return `ReadOnlyMemory<byte>` (from `ArrayBufferWriter<byte>.WrittenMemory`) from `CreateRequestBody` and send via `new ReadOnlyMemoryContent(requestBody)` instead of calling `buffer.WrittenSpan.ToArray()` + `new ByteArrayContent(...)`.
  - Rewrite `AnthropicMessagesChatClient.MergeAssistantText` to accumulate consecutive `TextContent` segments into a `StringBuilder` and a single `List<AIAnnotation>` (emitted once when a non-text item or end-of-sequence is reached), reducing concatenation from `O(T^2)` to `O(T)`.

### 5. Cache `ChatGptAccountMetadataStore` and Parallelize Model Discovery

- **Targets**:
  - `Maieutics/Providers/ChatGpt/ChatGptAccountMetadataStore.cs` (`List`, `TryGet`, write methods)
  - `Maieutics/Configuration/MaieuticsModelCatalog.cs` (`GetDiscoveredModelsAsync`, `GetCachedAutomaticModelProfiles`, `WarmUncachedModelDiscoveryAsync`, `ResolveAutomaticProfile`, `SelectNamedRuntimeProfileLocked`, `GetContextWindow`)
- **Current behavior**:
  - `ChatGptAccountMetadataStore.List` and `TryGet` perform uncached `File.ReadAllBytes` + JSON deserialization on every call, including while `MaieuticsModelCatalog` holds `lock (_gate)`.
  - `GetDiscoveredModelsAsync` awaits each provider's HTTP discovery sequentially in a `foreach` loop.
  - `SelectNamedRuntimeProfileLocked` and `GetContextWindow` linearly iterate `snapshot.Profiles.Keys` even though `snapshot.Profiles` is already a case-insensitive dictionary.
- **Target design**:
  - Add an in-memory cache in `ChatGptAccountMetadataStore` keyed by the file's `(LastWriteTimeUtc.Ticks, Length)` (preserving cross-process freshness when another `maieutics` process updates auth metadata), updating the cache atomically on local writes and returning immutable snapshots so callers never mutate cached state.
  - Move `ChatGptAuthService` disk/cache lookups out of `MaieuticsModelCatalog._gate` where feasible (reading account revision/models into local variables before taking `_gate`).
  - Parallelize `GetDiscoveredModelsAsync` across independent provider sources using `Task.WhenAll` (matching `WarmUncachedModelDiscoveryAsync`) while preserving deterministic output ordering.
  - Replace linear `snapshot.Profiles.Keys` scans in `SelectNamedRuntimeProfileLocked` and `GetContextWindow` with direct `TryGetValue` lookups.

### 6. Consolidate Provider Boilerplate and Slim the `IChatClient` Decorator Stack

- **Targets**:
  - `Maieutics/Providers/Probing/EndpointProbeHttp.cs` and provider factories (`OpenAiChatClientFactory`, `AnthropicChatClientFactory`, `GeminiChatClientFactory`, `ChatGptChatClientFactory`, `PluginModelProviderFactory`)
  - `Maieutics/Providers/OpenAI/BuiltinToolCallLimitChatClient.cs`, `AnthropicMessagesChatClient.cs`, `GeminiChatClient.cs`
- **Target design**:
  - Extract shared helpers in `Maieutics/Providers/` for:
    - `OnePixelPng` probe payload bytes,
    - `EnsureTrailingSlash(Uri)`,
    - `ResolveApiKeySecret(...)` binding helper,
    - HTTP status-code to `EndpointProbeOutcome` classification.
  - Audit and unify `AgentBuiltinToolBudget` enforcement: keep request-time native limits (`MaxToolCallCount` for OpenAI, `max_uses` for Anthropic) in request option mapping, while consolidating runtime post-response enforcement into a single boundary (either strictly in `RecordingChatClient`, or if unit tests exercise provider clients standalone without `AgentSession`, document and keep a single shared helper without stacking redundant `BuiltinToolCallLimitChatClient` wrappers on top of `RecordingChatClient`).

---

## Invariants and Guardrails

- **`IChatClient` boundary**: `Microsoft.Extensions.AI.IChatClient` remains the sole model boundary (`Maieutics.Agent/AGENTS.md`); SDK/transport exceptions must still normalize at `ProviderErrorChatClient`.
- **Provider generation retirement**: Replaced/removed `IConfiguredChatClientSource` and `IChatClient` instances must never be disposed while any active run lease references them; shared static `SocketsHttpHandler`s must never be disposed by per-generation clients.
- **Security & logging**: Never log secrets, authorization headers, bearer tokens, or raw ChatGPT/OAuth tokens (`AGENTS.md` CodeQL gate).
- **Anthropic & ChatGPT protocol fidelity**: Preserve exact Anthropic raw-block replay (citations, encrypted thinking signatures) and exact ChatGPT `/responses` field normalization (`store=false`, `stream=true`, `include`, `reasoning.summary`, `tools`/`tool_choice`).
- **NativeAOT**: All JSON serialization/deserialization on provider and metadata paths must use source-generated contexts or `Utf8JsonWriter`/`JsonDocument` directly (no reflection).

---

## Verification and Test Plan

### Targeted Tests to Add / Update

1. **`ResponsesApplyPatchChatClient` regression tests**:
   - Message containing `[apply_patch call, plain TextContent, apply_patch call]` verifying `ConvertInboundContents` produces exact elements without duplication or missing items.
   - Multi-iteration replay test verifying `ReadCallItem` round-trips patch operations cleanly.
2. **Disposal & ownership tests**:
   - `CapabilityDegradationChatClient.Dispose()` verifies both `inner` and `flavorFallback` are disposed.
   - Provider generation reload test verifying retired `IConfiguredChatClientSource` instances are disposed only after the final active run lease completes.
3. **`ChatGptAuthTransportHandler` tests**:
   - Byte-for-byte semantic equivalence tests comparing streaming `Utf8JsonWriter` normalization against all existing `/responses` normalization cases (including unsupported field stripping, `input` preservation, `instructions` fallback, `tools`/`tool_choice`, `include`, and large base64 image payloads).
4. **`AnthropicMessagesChatClient` & `ChatGptAccountMetadataStore` tests**:
   - `MergeAssistantText` test with many consecutive text segments and annotations verifying exact merged output.
   - `ChatGptAccountMetadataStore` cache hit test (no re-read when mtime/size unchanged) and cross-process invalidation test (re-reads when file modified externally).
   - `GetDiscoveredModelsAsync` concurrent execution test verifying deterministic ordering and parallel latency.

### Verification Commands

```bash
dotnet build Maieutics.slnx -warnaserror
dotnet test Maieutics.Product.Tests/Maieutics.Product.Tests.csproj --filter "FullyQualifiedName~Provider|FullyQualifiedName~OpenAi|FullyQualifiedName~Anthropic|FullyQualifiedName~Gemini|FullyQualifiedName~ChatGpt|FullyQualifiedName~ModelCatalog|FullyQualifiedName~Probe"
dotnet format Maieutics.slnx --verify-no-changes
```

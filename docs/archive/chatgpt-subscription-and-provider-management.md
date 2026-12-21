# ChatGPT Subscription Provider, Native Secret Storage, and Provider Management

## Scope

Add a zero-config built-in `ChatGpt` subscription provider backed by platform-native secret storage, extend secret storage to API provider keys, and provide a shared provider and model management surface across the browser application, VS Code extension, and command language.

## Platform-Native Secret Storage and Isolation

`Maieutics/Secrets/` provides a NativeAOT-compatible `ISecretStore` abstraction keyed by `SecretKey(Namespace, Name)` and scoped per normalized `DataRoot` so isolated workspaces and tests do not collide with user credentials.

| Platform | Backend | Implementation details |
| --- | --- | --- |
| macOS | `MacOsKeychainSecretStore` | `Security.framework` generic password items via `[LibraryImport]`. Omits data-protection-only `kSecAttrAccessible` attributes unsupported by unsigned/ad-hoc CLI binaries. `SecretStoreFactory` probes Keychain availability at startup and falls back to `RestrictedFileSecretStore` when Keychain access is unavailable. |
| Windows | `WindowsDpapiSecretStore` | `CryptProtectData` / `CryptUnprotectData` (`CurrentUser`, `CRYPTPROTECT_UI_FORBIDDEN`, per-key entropy) written atomically under `DataRoot/secrets/` with owner-only NTFS ACLs, avoiding the Windows Credential Manager 2560-byte payload limit. |
| Linux | `LinuxSecretServiceStore` | Dynamic `NativeLibrary.TryLoad("libsecret-1.so.0")` against D-Bus Secret Service; automatically falls back to `RestrictedFileSecretStore` (`0700` directory, `0600` atomic files) when headless or without a session bus. |

### Isolation and Cross-Process Ownership

- **Metadata and secret separation**: Non-secret ChatGPT account summaries live in `DataRoot/credentials/chatgpt-accounts.json` (`ChatGptAccountMetadataStore`); OAuth tokens live exclusively in `ISecretStore` (`chatgpt` namespace). Listing accounts or reading status never touches the OS keychain.
- **Per-account backend ownership and credential revision**: Each account record persists `StorageBackend` and a unique `CredentialRevision`. Cross-process writes acquire a sibling `.lock` file before the in-process `Lock` (`fileLock -> _gate`). Login, token refresh, token acquisition, model recording, and logout verify backend ownership and `CredentialRevision` inside the cross-process lock so stale refreshes, stale discovery responses, or backend fallback switches cannot overwrite newer logins or resurrect logged-out credentials.
- **API provider secrets**: `ApiKeySecretStore` stores provider API keys in `ISecretStore` (`apikey` namespace) using direct read-through with zeroized buffers and no stale in-process cache. `ProviderConfigurationService` preserves existing Unix file permissions (such as `0600`), reference-counts shared `ApiKeySecret` names on deletion or rotation, and rolls back secrets before files and compensating reloads on rejection or cancellation.
- **Process sandbox protection**: `ProcessReadProtection` blocks agent subprocesses from reading `DataRoot`, macOS Keychains, and `.codex`. Maieutics does not share or import `~/.codex/auth.json`.
- **Log hygiene**: OAuth tokens, authorization headers, device codes, OAuth authorization URLs, and raw upstream error bodies are never written to logs or output channels.

## ChatGPT OAuth Authentication and Codex Responses Adaptation

### OAuth Flows (`ChatGptAuthService`)

- **PKCE loopback (default)**: Uses `https://auth.openai.com/oauth/authorize` and `/oauth/token` with S256 PKCE and constant-time `state` comparison on `http://localhost:1455/auth/callback` (fixed port required by OpenAI's exact `redirect_uri` registration for `app_EMoamEEZ73f0CkXaXp7hrann`). Returns `oauth_callback_port_in_use` when port `1455` is occupied.
- **Device Code**: Uses `/api/accounts/deviceauth/usercode` and `/api/accounts/deviceauth/token` with structured cancellation and TTL bounds for remote, container, WSL, or port-conflicted environments.
- **Manual callback URL**: Accepts pasted callback URLs via `/v1/auth/chatgpt/login/{flowId}/callback`, linked to the flow's cancellation token and logout epoch so concurrent logout cancels in-flight exchanges cleanly.
- **Single-flight refresh and model preservation**: Per-account `SemaphoreSlim` coordinates refreshes and checks `CredentialRevision` before committing rotated tokens. Token refresh preserves cached models; direct relogin in the same account slot carries over prior models only when `AccountId`, `Email`, and `PlanType` all match, clearing them otherwise.

### Zero-Config Activation and Dynamic Model Discovery

- Signing in injects a synthetic `chatgpt` (or `chatgpt-<account>`) source via `MaieuticsRuntimeConfiguration.AddChatGptSubscriptionSources` and a ready-to-use `chatgpt` profile without editing `maieutics.json`. Explicit configuration for the same account takes precedence.
- Models are discovered dynamically from `GET https://chatgpt.com/backend-api/codex/models?client_version=0.999.0` using `originator: codex_cli_rs`, ordered by server `priority` (filtering `supported_in_api: false` and falling back to hidden entries only when no visible models exist). No hardcoded fallback model catalog is maintained.
- Discovered models are persisted in account metadata; the top model backs the synthetic `chatgpt` profile and additional models appear as `@chatgpt/<model>`. Runtime `_discoveryCache` entries carry `CredentialRevision` and invalidate immediately across processes when credentials change or sign out.

### Codex Responses Protocol Adaptation

- **`ChatGptResponsesAdapterChatClient`**: Converts non-streaming `GetResponseAsync` calls (such as compaction) into streaming aggregation, folds `ChatOptions.Instructions` and leading system messages into a non-empty `instructions` string, enforces `StoredOutputEnabled = false`, and clears unsupported output ceilings.
- **`ChatGptAuthTransportHandler`**: Injects `Authorization`, `ChatGPT-Account-ID`, `originator`, `User-Agent`, and `Accept: text/event-stream`; performs single-retry `401` refresh; normalizes `/responses` payloads (`store: false`, `stream: true`, strips unsupported top-level fields, maps `reasoning.summary = "concise"` to `"auto"`, renames `web_search_preview*` to `web_search` in place across `tools` and `tool_choice` while preserving sibling properties, strips `apply_patch` while narrowing conflicting `tool_choice` / emptied `allowed_tools` / sole-tool `"required"` to `"none"`, and ensures `include: ["reasoning.encrypted_content"]`).
- **Bounded error diagnostics**: Diagnostic logging reads at most `ProviderErrors.MaximumErrorBodyBytes` (64 KB), restores partially read or oversized streams via `PrefixedReadStream`, disposes the `HttpResponseMessage` if cancelled during pre-read, and logs only HTTP status plus allowlisted structured `type` and `code` tokens.
- **Capabilities and pricing**: Because the Codex backend does not accept the OpenAI platform `apply_patch` hosted tool type, `CapabilityRegistry` (`chatgpt.com`), `ChatGptSource.FormatCapabilities` (`["WebSearch", "ImageInput", "Shell"]`), `ProbeAsync` (`ApplyPatch: false`), and `ChatGptSource.Create` all disable `ApplyPatch` so standard editing functions (`write_text`, `edit_text`) remain available. `ModelPricing` reports subscription usage without API dollar cost estimates.

## Provider & API Management Surface

### Frontend REST Contract (`FrontendHost`)

- **ChatGPT Auth**: `GET /v1/auth/chatgpt/accounts`, `POST /v1/auth/chatgpt/login`, `GET /v1/auth/chatgpt/login/{flowId}`, `POST /v1/auth/chatgpt/login/{flowId}/callback`, `DELETE /v1/auth/chatgpt/login/{flowId}`, `DELETE /v1/auth/chatgpt/accounts/{account}`.
- **Provider & Profile Configuration**: `GET /v1/providers/config` (includes SHA-256 `configFingerprint`), `PUT/DELETE /v1/providers/sources/{sourceId}`, `POST /v1/providers/profiles/batch`, `PUT/DELETE /v1/providers/profiles/{profileId}`, `PUT /v1/providers/default-profile`.
- **Atomic batch updates and optimistic concurrency**: `ProviderConfigurationService.BatchUpdateProfilesAsync` validates and applies profile upserts and deletes in a single cross-process file lock and reload with rollback on failure. Requests carry `CreateOnly` (rejecting case-insensitive collisions with configured or synthetic profiles), `ExpectedSourceId` (verifying profile ownership before update or deletion), and `ExpectedConfigFingerprint` (returning HTTP 409 `configuration_conflict` when the config file changed in another window or process).

### Shared UI, Model Selectors, and Commands

- **Shared UI (`deno/maieutics-ui/vue/`)**: Composable, localized (`en`, `zh-CN`), externally themed components (`ApiManagementView.vue`, `ChatGptSubscriptionSection.vue`, `ApiProviderListSection.vue`, `ProviderModelList.vue`, `ProviderModelPickerDialog.vue`) mounted in both the browser app (`deno/maieutics-web`) and the VS Code extension (`maieutics.manageProviders` Webview panel plus `signInChatGpt`, `signOutChatGpt`, and `chatGptAuthStatus` commands).
- **Provider-centric model picker**: Models are fetched automatically per source and toggled via checkboxes with expandable parameter customization, mutually-exclusive radio default selection, live case-insensitive ID uniqueness validation (`validateModelPickerBatch`), and atomic batch submission shared across bulk picking, single-profile editing, and single-profile deletion.
- **Model-first selectors**: `formatModelProfileDisplay` and `resolveDefaultModelProfileLabel` display model-first labels across Web UI and VS Code pickers and composer indicators, resolving `Follow default` from the globally `selected` profile rather than session overrides.
- **Command language**: `%auth status`, `%auth login chatgpt [account] [--device]`, and `%auth logout chatgpt [account]` with interactive browser launching (`BrowserLauncher`).
- **UI architecture skill**: Frontend styling, composition, themeability, and localization conventions are consolidated in `.agents/skills/maieutics-ui/SKILL.md` and referenced from `deno/AGENTS.md`.

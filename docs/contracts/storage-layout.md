# Storage Layout & Filesystem Access Contract

Maieutics is a single-process, one-to-many host serving multiple workspaces, concurrent sessions,
and multiple frontend connections simultaneously. Every filesystem path read or written by the host,
its Deno child processes, or the VS Code extension belongs to a documented category in this contract.

`Maieutics.Agent` performs no disk I/O. All persistence, caching, runtime IPC, configuration, and
workspace filesystem access live behind host-side services in `Maieutics/`.

## Design Invariants

1. **CLI > Environment > Platform default** — Every machine-local storage root and file path can be
   relocated via command-line argument (highest priority) or environment variable (second priority,
   with standard .NET hierarchical `Maieutics__*` variables outranking shortcut `MAIEUTICS_*`
   aliases). Relative override paths resolve against the startup working directory.
2. **Single composition-root resolution, zero fallback paths** — `ApplicationPaths.Resolve(...)` is
   invoked only at composition roots (`MaieuticsHost.CreateApplicationBuilder` and
   `PluginCli.RunAsync`). Runtime types never fall back to `Environment.GetFolderPath`,
   `Path.GetTempPath`, or static singletons.
3. **One narrow interface per `ApplicationPaths` property** — Each property on `ApplicationPaths`
   corresponds to a dedicated interface (for example `IDataRootPath`, `ICacheRootPath`,
   `IRuntimeRootPath`, `ITempRootPath`, `IEndpointProbesPath`, `IPluginsLockPath`). Every service
   injects only the narrow interface(s) for the exact path boundary it owns.
4. **Single-service structured storage encapsulation** — Each structured file or database on disk
   is encapsulated by one service (for example `PluginLockStore` for `plugins.lock.json`,
   `PluginApprovalStore` for `plugin-approvals.json`, `EndpointProbeStore` for
   `endpoint-probes.json`). Other components depend on that service and remain isolated from the
   filesystem.
5. **Complete classification** — Every direct disk access across C#, Deno child processes, and the
   VS Code extension maps to one of the categories defined below.

## Machine-Local Roots

All roots below are captured once at startup; changing them requires a process restart.

| Category | CLI argument(s) | Environment variable(s) | Narrow interface | macOS default | Linux default | Windows default |
| --- | --- | --- | --- | --- | --- | --- |
| **Config root** | `--config-dir`, `--Maieutics:ConfigRoot` | `MAIEUTICS_CONFIG_DIR`, `Maieutics__ConfigRoot` | `IConfigRootPath` | `~/Library/Application Support/Maieutics` | `$XDG_CONFIG_HOME/Maieutics` (fallback `~/.config/Maieutics`) | `%APPDATA%\Maieutics` |
| **Active config file** | `--config` | `MAIEUTICS_CONFIG` | *(resolved by `MaieuticsConfigurationFile`)* | `<executableDir>/maieutics.json` if present, else `<ConfigRoot>/maieutics.json` | `<executableDir>/maieutics.json` if present, else `<ConfigRoot>/maieutics.json` | `<executableDir>\maieutics.json` if present, else `<ConfigRoot>\maieutics.json` |
| **Plugins code root** | `--plugins-dir`, `--Maieutics:PluginsRoot` | `MAIEUTICS_PLUGINS_ROOT`, `Maieutics__PluginsRoot` | `IPluginsRootPath` | `<ConfigRoot>/plugins` | `<ConfigRoot>/plugins` | `<ConfigRoot>\plugins` |
| **Persistent data root** | `--data-dir`, `--Maieutics:DataRoot` | `MAIEUTICS_DATA_DIR`, `Maieutics__DataRoot` | `IDataRootPath` | `~/Library/Application Support/Maieutics` | `$XDG_DATA_HOME/Maieutics` (fallback `~/.local/share/Maieutics`) | `%LOCALAPPDATA%\Maieutics` |
| **Rebuildable cache root** | `--cache-dir`, `--Maieutics:CacheRoot` | `MAIEUTICS_CACHE_DIR`, `Maieutics__CacheRoot` | `ICacheRootPath` | `~/Library/Caches/Maieutics` | `$XDG_CACHE_HOME/Maieutics` (fallback `~/.cache/Maieutics`) | `%LOCALAPPDATA%\Maieutics\cache` |
| **Runtime IPC root** | `--runtime-dir`, `--Maieutics:RuntimeRoot` | `MAIEUTICS_RUNTIME_DIR`, `Maieutics__RuntimeRoot` | `IRuntimeRootPath` | `$XDG_RUNTIME_DIR/Maieutics` (if rooted) else `<TempPath>/Maieutics-runtime-<user>` | `$XDG_RUNTIME_DIR/Maieutics` (if rooted) else `<TempPath>/Maieutics-runtime-<user>` | `null` (Windows uses named pipes) |
| **Temporary staging root** | `--temp-dir`, `--Maieutics:TempRoot` | `MAIEUTICS_TEMP_DIR`, `Maieutics__TempRoot` | `ITempRootPath` | `<TempPath>/Maieutics-temp-<user>` | `<TempPath>/Maieutics-temp-<user>` | `%TEMP%\Maieutics` |
| **External packaged assets** | `--share-dir`, `--Maieutics:ShareRoot` | `MAIEUTICS_SHARE_DIR`, `Maieutics__ShareRoot` | `IShareRootPath` | Auto-probed `share/maieutics` beside executable (`../share/maieutics`, `share/maieutics`, or base dir) | Auto-probed `share/maieutics` beside executable (`../share/maieutics`, `share/maieutics`, or base dir) | Auto-probed `share\maieutics` beside executable |
| **Plugin approvals file** | `--plugin-approvals`, `--Maieutics:PluginApprovalsPath` | `MAIEUTICS_PLUGIN_APPROVALS`, `Maieutics__PluginApprovalsPath` | `IPluginApprovalsPath` | `<DataRoot>/plugin-approvals.json` | `<DataRoot>/plugin-approvals.json` | `<DataRoot>\plugin-approvals.json` |
| **User skills root** | `--user-skills-dir`, `--Maieutics:Skills:UserRoot` | `MAIEUTICS_USER_SKILLS_DIR`, `Maieutics__Skills__UserRoot` | `IUserSkillsRootPath` | `~/.agents/skills` | `~/.agents/skills` | `%USERPROFILE%\.agents\skills` |
| **Diagnostic log directory** | `--log-dir`, `--Maieutics:LogDirectory` | `MAIEUTICS_LOG_DIR`, `Maieutics__LogDirectory` | `ILogDirectoryPath` | Disabled (`null`) unless configured | Disabled (`null`) unless configured | Disabled (`null`) unless configured |
| **Frontend discovery file** | `--frontend-discovery`, `--Maieutics:Frontend:DiscoveryFile` | `MAIEUTICS_FRONTEND_DISCOVERY`, `Maieutics__Frontend__DiscoveryFile` | *(on `FrontendOptions`)* | `<TempRoot>/maieutics-web-<pid>-<guid>.json` (browser mode only) | `<TempRoot>/maieutics-web-<pid>-<guid>.json` (browser mode only) | `<TempRoot>\maieutics-web-<pid>-<guid>.json` (browser mode only) |

Notes:

- `DataRoot` may also be supplied in `maieutics.json` (`Maieutics:DataRoot`) when neither CLI nor
  environment overrides it; both `MaieuticsHost` and `maieutics plugin` CLI apply this setting
  through `ResolvedApplicationPaths.ApplyConfiguredDataRoot`, marking the data root as custom so
  Keychain / Secret Service / DPAPI scopes stay isolated and both entrypoints share one data root.
- Non-rooted `XDG_*` values are ignored per the XDG Base Directory specification.
- On Unix, `RuntimeRoot` and `TempRoot` (as well as every private subdirectory created under
  `TempRoot`) are created with owner-only `0700` permissions when absent. Existing directories are
  never `chmod`ded; symbolic links and directories with group/other access bits (such as `/tmp`) are
  rejected with an actionable error. Socket filenames use a compact `<prefix>-<8hex>.sock` form and
  `ApplicationPaths.CreateUnixSocketPath` rejects paths exceeding the 103-byte UTF-8 `sun_path`
  budget with an actionable error pointing to `--runtime-dir` / `MAIEUTICS_RUNTIME_DIR`.

## Storage Categories & Encapsulating Services

### 1. Configuration & Host Permissions (`ConfigRoot`)

| Path | Narrow interface | Encapsulating service(s) | Purpose & lifecycle |
| --- | --- | --- | --- |
| `<ConfigRoot>/maieutics.json` (or `--config` / `MAIEUTICS_CONFIG` / portable beside executable) | `IConfigRootPath` | `MaieuticsConfigurationFile` (resolve, validate, watch/hash), `ProviderConfigurationService` (locked atomic provider/profile writes) | Active host configuration. Watched for hot reload; invalid updates retain the last-known-good snapshot. Protected from sandboxed subprocesses. |
| `<activeConfigDir>/permissions.json` | *(sibling of active `maieutics.json`)* | `MaieuticsRuntimeConfiguration` + `PermissionProfileLoader` | Optional host-wide permission profile watched alongside `maieutics.json`. |
| `<activeConfigDir>/maieutics.json.lock` | *(sibling of active `maieutics.json`)* | `ProviderConfigurationService` | Exclusive write lock for serialized provider/profile updates to `maieutics.json`. |

### 2. Plugins Code Root (`PluginsRoot`)

| Path | Narrow interface | Encapsulating service(s) | Purpose & lifecycle |
| --- | --- | --- | --- |
| `<PluginsRoot>/<plugin>/maieutics.json`, `deno.json`, source files, optional compatibility manifests | `IPluginsRootPath` | `PluginDiscovery` / `PluginManifest` / `CompatibilityAdapters` (read), `PluginInstallationManager` (install/update/remove), `PluginWatcherReloadCoordinator` (watch) | User-installed global plugin source trees. |
| `<PluginsRoot>/.installing/` | `IPluginsRootPath` | `PluginInstallationManager` | Same-volume staging and rollback backup directory used during atomic plugin install, update, and removal. |

### 3. Persistent Application Data (`DataRoot`)

All durable machine-local state lives under `DataRoot`. Process sandboxes deny read access to
sensitive subtrees (`agent/`, `plugin-data/`, `plugin-approvals.json`, `credentials/`, `secrets/`).

| Path | Narrow interface | Encapsulating service | Format & lifecycle |
| --- | --- | --- | --- |
| `<DataRoot>/plugin-data/<pluginDir>/` | `IPluginDataRootPath` | `PluginHostManager` (path assignment via `PluginStoragePaths`), `deno/maieutics-plugin-host/storage_engine.ts` (`local-storage.db` SQLite per plugin) | Durable per-plugin key-value storage for global plugins. Colliding directory derivations are disabled rather than shared. |
| `<DataRoot>/plugin-approvals.json` (overridable) | `IPluginApprovalsPath` | `PluginApprovalStore` (coordinated by `PluginApprovalCoordinator`) | Persisted user consent records keyed by plugin identity and declaration fingerprint. Atomic temp-and-replace writes. |
| `<DataRoot>/plugins.lock.json` (+ `.lock`) | `IPluginsLockPath` | `PluginLockStore` (used by `PluginInstallationManager` and `PluginHostManager`) | Pinned external plugin sources, revisions, and integrity metadata; cross-process write lock in `.lock`. |
| `<DataRoot>/endpoint-probes.json` | `IEndpointProbesPath` | `EndpointProbeStore` | Persisted TTL-bound model/endpoint capability probe cache. Atomic writes; clearable from the UI. |
| `<DataRoot>/credentials/chatgpt-accounts.json` (+ `.lock`) | `IChatGptAccountsPath` (parent `ICredentialsRootPath`) | `ChatGptAccountMetadataStore` | Non-secret ChatGPT subscription account metadata; bearer tokens live only in `ISecretStore`. |
| `<DataRoot>/secrets/` | `ISecretsRootPath` | `SecretStoreFactory` (`WindowsDpapiSecretStore`, `RestrictedFileSecretStore`; macOS uses OS Keychain without writing here) | Protected secret blobs (`0700` dir / `0600` files on Unix; DPAPI blobs on Windows) when OS keychain is unavailable or file store is selected. |
| `<DataRoot>/agent/families/<familyId>/history.db` (+ SQLite WAL/SHM) | `IAgentFamiliesRootPath` (parent `IAgentRootPath`) | `AgentSessionRegistry` + `SqliteTranscriptStore` | Authoritative per-fork-family conversation transcript database. |
| `<DataRoot>/agent/objects/<prefix>/<sha256>` | `IAgentObjectsRootPath` | `ObjectStore` | Content-addressed immutable binary blobs (images, attachments, checkpoint snapshots). |
| `<DataRoot>/agent/objects/.staging/` | `IAgentStagingRootPath` | `ObjectStore` | Same-volume ingest staging for atomic blob publication into `objects/`. |
| `<DataRoot>/agent/view/sessions/<sessionId>/` | `IAgentViewSessionsRootPath` | `MaieuticsAgentSessionManager` | Derived per-session relative links pointing into `agent/objects/`. |
| `<DataRoot>/agent/memory.json` | `IAgentMemoryPath` | `MemoryStore` | User- and project-scoped persistent memory notes. Atomic writes. |
| `<DataRoot>/agent/checkpoints.db` | `IAgentCheckpointsPath` | `WorkspaceCheckpoints` | SQLite index of bounded workspace before-image checkpoints backed by `ObjectStore`. |
| `<DataRoot>/workspaces/` | `IWorkspacesRootPath` | `WorkspaceRegistry` + `WorkspaceStore` | Root for managed workspaces (`<id>/`), `locations.json` (workspace registry index), and `.external-state/<hash>/` (isolated product state for external workspaces). |

The object store creates staging directories on first ingest. The model-facing object_fetch
tool accepts JSON up to 16 MiB and returns object_too_large for larger payloads. Transcript
schema 16 indexes parent relationships and retention order. Replay can skip obsolete turns
while keeping the full history available to inspection and forks.

### 4. Rebuildable Caches (`CacheRoot`)

Every directory under `CacheRoot` is safe to delete while the host is stopped; the host rebuilds it
on demand. On Windows, `CacheRoot` is intentionally separated from `DataRoot`
(`%LOCALAPPDATA%\Maieutics\cache` vs `%LOCALAPPDATA%\Maieutics`).

| Path | Narrow interface | Encapsulating service | Purpose |
| --- | --- | --- | --- |
| `<CacheRoot>/runtime/<hash>/` | `IDenoRuntimeCachePath` | `DenoModuleCache` | Materialized Deno runtime modules (`maieutics-deno-repl`, `maieutics-plugin-host`, `maieutics-plugin-sdk`, `maieutics-repl-client`, `maieutics-runtime`, `shared`, `maieutics-builtin-plugins`) keyed by content digest. |
| `<CacheRoot>/plugin-imports/<hash>/deno.json` | `IPluginImportsCachePath` | `DenoModuleCache` / `PluginHostModule` | Content-addressed merged import-map root configs for plugin host launches. |
| `<CacheRoot>/plugin-components/<hash>/component.json` | `IPresenterComponentCachePath` | `FrontendPresenterComponentCache` | Compiled presenter component bundles keyed by source and SDK digest. |
| `<CacheRoot>/output-renderer/deno/` | `IOutputRendererDenoCachePath` | `FrontendOutputRenderer` | Dedicated `DENO_DIR` cache for the output renderer subprocess. |

### 5. Ephemeral Runtime IPC (`RuntimeRoot`)

| Path | Narrow interface | Encapsulating service | Platform behavior & lifecycle |
| --- | --- | --- | --- |
| `<RuntimeRoot>/c-<8hex>.sock` | `IRuntimeRootPath` | `ReplControlHost` | Unix domain socket for REPL/plugin host control bus and HTTP/WebSocket relay. Deleted on shutdown; Windows uses a loopback/named-pipe bootstrap instead. |
| `<RuntimeRoot>/b-<8hex>.sock` | `IRuntimeRootPath` | `DenoPermissionBroker` | Unix domain socket for the Deno runtime permission broker (`DENO_PERMISSION_BROKER`). Deleted on disposal; Windows uses a named pipe. |

### 6. Process-Private Temporary Staging (`TempRoot`)

Files under `TempRoot` are ephemeral and tied to an active process, launch, or render operation.

| Path | Narrow interface | Encapsulating service | Lifecycle |
| --- | --- | --- | --- |
| `<TempRoot>/rendering/` | `IOutputRendererStagingRootPath` | `FrontendOutputRenderer` | Process-private, rebuildable staging directory for the extracted output renderer entry (`service.js`) and its code-split `chunk-*.js` modules. Protected from sandboxed subprocesses. |
| `<TempRoot>/mc-repl-lock-<guid>/deno.lock` | `ITempRootPath` | `DenoReplModule` | Per-host mutable copy of the REPL lockfile so multiple hosts never contend on one lockfile; deleted on disposal. |
| `<TempRoot>/mc-plugins-<guid>.json` | `ITempRootPath` | `PluginHostManager` | Ephemeral plugin host launch configuration file passed to `maieutics-plugin-host/mod.ts`; deleted after host stop/exit. |
| `<TempRoot>/maieutics-spawn-<guid>/` | `ITempRootPath` | `PolicyProcessSandboxPolicy` | Launch-owned private temporary tree (`TMPDIR`/`TMP`/`TEMP`) for sandboxed terminal and REPL child commands; removed on exit or cancellation. |
| `<TempRoot>/maieutics-web-<pid>-<guid>.json` | `ITempRootPath` | `FrontendOptions` | Owner-only (`0600` on Unix) browser discovery file carrying listener URL and bearer secret (when `--web` is active and `--frontend-discovery` is not explicitly set). Deleted on shutdown; protected from sandboxed subprocesses. |

### 7. External Packaged Assets (`ShareRoot`)

`IBundledAssets` (implemented by `BundledAssets(IShareRootPath)`) provides a single read-only
abstraction over packaged product assets (`Skills/`, `Deno/`, `Web/`).

- **Packaging modes**:
  - `Embedded` (default): assets are embedded in the `Maieutics` assembly; files under `ShareRoot`
    override individual logical paths when present.
  - `External` (e.g. Homebrew / Unix package layouts): assets are installed under `share/maieutics/`
    with zero embedded copies in the binary.
- **`ShareRoot` auto-resolution order**:
  1. `--share-dir` / `MAIEUTICS_SHARE_DIR` (if configured)
  2. `<executableDir>/../share/maieutics` (Unix prefix layout such as `/opt/homebrew/share/maieutics`)
  3. `<executableDir>/share/maieutics`
  4. `<AppContext.BaseDirectory>/share/maieutics`
- **Consumers**: `BrowserFrontend` (`Web/`), `FrontendOutputRenderer` (`Deno/maieutics-output-renderer/`),
  `DenoModuleCache` (`Deno/`), `BuiltInSkillSource` (`Skills/`).

### 8. Diagnostic File Logs (`LogDirectory`)

| Path | Narrow interface | Encapsulating service | Lifecycle |
| --- | --- | --- | --- |
| `<LogDirectory>/maieutics-<yyyyMMdd>-<pid>.log` | `ILogDirectoryPath` | `FileLoggerProvider` | Disabled by default (console-only). Enabled only when `--log-dir` / `MAIEUTICS_LOG_DIR` is set. See [Logging](logging.md). |

### 9. User Skills (`UserSkillsRoot`)

| Path | Narrow interface | Encapsulating service | Lifecycle |
| --- | --- | --- | --- |
| `<UserSkillsRoot>/**/SKILL.md` | `IUserSkillsRootPath` | `WorkspaceSkillCatalogRegistry` + `SkillCatalog` + `SkillDirectoryDiscovery` + `SkillResourceProvider` | User-authored skills merged below workspace skills and above built-in skills; watched for live updates. |

### 10. Workspace & Mounted Project Storage

Each workspace is either **managed** (under `<WorkspacesRoot>/<id>/`) or **external** (at a
user-selected filesystem path). Product metadata for managed workspaces lives in
`<workspace>/.maieutics/`; product metadata for external workspaces is isolated in
`<WorkspacesRoot>/.external-state/<hash>/` so Maieutics never pollutes external repositories with
internal state.

| Path | Encapsulating service(s) | Purpose |
| --- | --- | --- |
| `<workspaceState>/workspace.json` | `WorkspaceStore` | Workspace metadata (id, label, root path, timestamps). |
| `<workspaceState>/registry.json` | `WorkspaceLinkRegistry` | Authoritative mounted project link registry (`projects/<name>` symlinks/junctions). |
| `<workspaceState>/permissions.json` | `WorkspacePermissionProfileStore` + `PermissionProfileLoader` | Per-workspace permission profile overlay. |
| `<workspaceState>/plugin-data/<pluginDir>/local-storage.db` | `PluginHostManager` (overlay config) + `deno/maieutics-plugin-host/storage_engine.ts` | Workspace-isolated SQLite key-value store for workspace overlay plugins. |
| `<workspace>/projects/<name>` | `Workspace` + `WorkspaceLinkRegistry` | Managed symlinks (Unix) / directory junctions (Windows) to mounted external projects. |
| `<workspace>/scratch/` | `Workspace` | Agent-owned persistent scratch space. |
| `<workspace>/.agents/skills/**/SKILL.md` | `WorkspaceSkillCatalogRegistry` + `SkillCatalog` | Workspace-scoped skills. |
| `<workspace>/.maieutics/plugins/` & compatibility directories (`.claude/commands`, `.claude/agents`, `.mcp.json`, `.claude/settings.json`) | `PluginDiscovery`, `WorkspaceCompatibilityAssets`, `MarkdownAssetCompiler`, `McpServerFile` | Workspace-scoped plugins and opt-in compatibility assets (subject to workspace approval). |
| Workspace & mounted project user files | `Workspace` (`WorkspaceFunctions`, `WorkspaceEditFunctions`, `WorkspaceResourceProvider`) | User business files accessed strictly through canonical `workspace://local/...` URIs with traversal, symlink, `.git`, `.maieutics`, and instruction-surface enforcement. |

### 11. Deno Subprocess & VS Code Extension Disk Access

Subprocesses and editor extensions never invent independent machine-local storage roots:

| Process / component | Source file(s) | Disk location accessed | Category |
| --- | --- | --- | --- |
| Deno plugin host | `deno/maieutics-plugin-host/storage_engine.ts` | `local-storage.db` inside kernel-assigned `<PluginDataRoot>/<pluginDir>/` or `<workspaceState>/plugin-data/<pluginDir>/` | Category 3 (DataRoot) / Category 10 (Workspace state) |
| Deno plugin host | `deno/maieutics-plugin-host/mod.ts` | Kernel-generated `<TempRoot>/mc-plugins-<guid>.json` (read-only startup config) | Category 6 (TempRoot) |
| Deno plugin host | `deno/maieutics-plugin-host/host.ts` | `Deno.watchFs` on plugin-declared, approval-scoped filesystem trigger paths | Category 10 (Workspace / approved paths) |
| Deno REPL worker | `deno/maieutics-deno-repl/repl_worker.ts` | `Deno.readFile` inside `Deno.jupyter.image(path)`, mediated by `DenoPermissionBroker` | Category 10 (Workspace / approved paths) |
| Deno output renderer | `deno/maieutics-output-renderer/` | `DENO_DIR` = `<CacheRoot>/output-renderer/deno`, staged script in `<TempRoot>/rendering/` | Category 4 (CacheRoot) / Category 6 (TempRoot) |
| VS Code extension | `deno/maieutics-vscode/connection.ts` | Generates `join(tmpdir(), "maieutics-vscode-discovery-<uuid>.json")` as `--frontend-discovery` for the supervised `maieutics` child, reads it on startup, and deletes it on shutdown | Category 6 (TempRoot / explicit discovery path) |
| VS Code extension | `deno/maieutics-vscode/attachments.ts`, `conversationPanels.ts`, `ideExecution.ts` | Reads/saves user-selected files and workspace documents via `vscode.workspace.fs` and `realpath` | Category 10 (Workspace / user-selected files) |
| Linux host sandbox | `Maieutics/Processes/PolicyProcessSandboxPolicy.cs` | Read-only `/proc/sys/` sysctl probe (`kernel.unprivileged_userns_clone`, AppArmor userns) | Host OS kernel introspection (read-only) |
| Linux host sandbox | `Maieutics/Processes/PolicyProcessSandboxPolicy.Bubblewrap.cs` | Empty mask placeholder file inside launch-owned `<TempRoot>/maieutics-spawn-<guid>/` | Category 6 (TempRoot) |
| IDE selector | `Maieutics/Frontend/IdeSelector.cs` | Reads user-configured discovery file when discovering external IDE instances | Category 6 (Discovery file) |

# Workspace Execution, Checkpoints, Permissions, and Compatibility Optimization

> **Archived status**: Completed on `perf/workspace-execution` (with enduring compatibility opt-in semantics synced into [configuration.md](../../contracts/configuration.md)). Implemented persisted checkpoint `Before` byte release, `CompleteRun` eviction, ephemeral 64 MiB global byte cap (preserving the active builder), `O(1)` per-edit SQLite upserts and bounded `LIMIT` trimming, shared `WorkspaceMutationSnapshot` between `WorkspaceChangeJournal` and `WorkspaceCheckpointStore`, single-pass candidate path normalization and span matching in `PermissionMatching`, `PermissionOverrideRegistry` child-order pruning and deletion cleanup, explicit `MarkdownAssets` opt-in for native plugin skill roots, case-sensitive `SKILL.md` enumeration, cached `O(T * N)` `McpResourceTemplateMatcher`, `TerminalRegistry` session-release cleanup, pooled `WorkspaceGitStatus` read buffers, and concurrent `PromptOrchestrator` collection without double subagent-profile snapshotting. Follow-ups intentionally deferred: watcher-backed `WorkspacePermissionProfileStore` and `WorkspaceCompatibilityAssets`, cached pre-normalized `EffectivePolicy`, and consolidating `SkillFrontmatter`/`MarkdownFrontmatter`.

## Context and Scope

Workspace tools, file checkpoints, permission evaluation, external compatibility asset discovery, skill discovery, MCP resource template matching, terminals, and prompt orchestration execute on the critical path of every agent turn and tool call. Audit of these subsystems identified major memory amplification, quadratic disk writes, and high-frequency synchronous filesystem scanning:

- `WorkspaceCheckpointStore._active` retains up to 512 builders × 16 MiB = **8 GiB** of raw `MutableFile.Before` byte arrays permanently in RAM even after bytes have already been written to `ObjectStore`, and `PersistLocked` re-upserts every previously touched file in the run (`O(N^2)` SQLite statements) plus scans all 512 checkpoint IDs on every single file edit.
- Every workspace file edit computes SHA-256 hashes, UTF-8 decoding, previews, and unified diffs redundantly across `WorkspaceChangeJournal` and `WorkspaceCheckpointStore`.
- Every workspace tool invocation triggers 4–5 synchronous filesystem syscalls in `WorkspacePermissionProfileStore.GetProfile` under a lock, rebuilds `EffectivePolicy`, and re-normalizes both the candidate path and every pattern inside `PermissionMatching.MatchesAny` with per-iteration string allocations.
- `WorkspaceCompatibilityAssets.Load` performs 5–10+ synchronous directory scans per call (invoked 3–10+ times per turn, including inside locks), `CompatibilityAdapters.AugmentNativeDescriptor` implicitly scans undeclared `skills/` directories on native `maieutics.json` plugins, and frontmatter parsing is duplicated across `SkillFrontmatter` and `MarkdownFrontmatter`.
- `TerminalRegistry` retains live PTY processes and `XTerm.Terminal` scrollback buffers with no cleanup when an Agent session is deleted or LRU-evicted.
- `McpResourceTemplateMatcher` has unmemoized exponential backtracking on multiple `{+var}` segments, `SkillDirectoryDiscovery` enumerates all files in every visited directory just to match `"SKILL.md"`, and `PromptOrchestrator` runs independent contributors sequentially while evaluating `MatchesPaths` twice.

### Exclusive Ownership Domain

- `Maieutics/Execution/` (`WorkspaceCheckpoints.cs`, `WorkspaceChangeJournal.cs`, `TerminalRegistry.cs`, `WorkspaceGitStatus.cs`)
- `Maieutics/Permissions/`
- `Maieutics/Compatibility/`
- `Maieutics/Skills/`
- `Maieutics/Mcp/`
- `Maieutics/Prompts/`

### Soft Dependencies

- Connects `TerminalRegistry` to the session eviction/deletion lifecycle hook introduced in [Agent Runtime, Persistence, and Session Lifecycle Optimization](agent-runtime-and-persistence-optimization.md).
- Watcher-backed `WorkspaceCompatibilityAssets` is consumed directly by [Plugin Host, Multi-Workspace, and Worker Optimization](plugin-host-multi-workspace-and-worker-optimization.md).

---

## Design and Implementation Specifications

### 1. Bounded Memory and `O(1)` Per-Edit Persistence in `WorkspaceCheckpointStore` + Unified `WorkspaceChangeJournal`

- **Targets**:
  - `Maieutics/Execution/WorkspaceCheckpoints.cs` (`Capture`, `PersistLocked`, `PersistBeforeImagesLocked`, `TrimPersistedLocked`, `TrimLocked`, `MutableFile`, `ReadBeforeBytes`)
  - `Maieutics/Execution/WorkspaceChangeJournal.cs` (`Record`, `Preview`)
- **Current behavior**:
  - `MutableFile.Before` holds up to 16 MiB `byte[]` buffers and is never cleared even after `PersistBeforeImagesLocked` writes them to `ObjectStore` and sets `file.Persisted = true`; `_active` retains up to 512 builders (up to 8 GiB total).
  - `PersistLocked` iterates all `builder.Files` on every single file edit (5,050 SQLite upserts for a 100-file run) and always runs `TrimPersistedLocked`, loading all 512 checkpoint GUIDs from SQLite even on updates to an existing checkpoint row.
  - `WorkspaceChangeJournal.Record` and `WorkspaceCheckpointStore.Capture` independently compute SHA-256 hashes (4× total), UTF-8 decoding (3× total), previews (2× duplicated helpers), and `UnifiedDiff.Create` (2× total).
- **Target design**:
  - **Release persisted `Before` bytes immediately**:
    - Store `bool BeforePreviewTruncated` and `long BeforeByteCount` on `MutableFile` so metadata never needs `Before.Length`.
    - When `databasePath is not null` and `file.Persisted` becomes `true`, set `file.Before = null` immediately (`ReadBeforeBytes` already falls back to `objectStore.Open(file.BeforeSha256)` for restore or for a subsequent edit to the same file in the same run).
    - When a run settles (or on checkpoint completion), evict persisted builders from `_active` (or cap `_active` to a small in-memory LRU, e.g., 16 recent completed summaries without `Before` byte arrays) since SQLite + `ObjectStore` already own durable checkpoint history.
    - In ephemeral mode (`databasePath is null`), enforce a global in-memory byte ceiling across `_active` (e.g., 64 MiB total, evicting oldest unpinned checkpoints first) in addition to the per-checkpoint 16 MiB cap.
  - **`O(1)` per-edit SQLite upsert**:
    - Pass only the newly captured/updated `MutableFile` into `PersistLocked(builder, modifiedFile, isNewCheckpoint)` so SQLite upserts only that single row in `checkpoint_files`.
    - Run `TrimPersistedLocked` only when `isNewCheckpoint` is `true`, and replace loading all 512 GUIDs with a bounded SQL query (`SELECT id FROM checkpoints ORDER BY created_at ASC, id ASC LIMIT MAX(0, (SELECT COUNT(*) FROM checkpoints) - @max)`).
  - **Shared `WorkspaceMutationSnapshot`**:
    - Extract one shared UTF-8-safe preview truncation helper and compute `beforeRevision`, `afterRevision`, `beforePreview`, `afterPreview`, and initial `diff` once into a `WorkspaceMutationSnapshot` passed to both `WorkspaceChangeJournal` and `WorkspaceCheckpointStore`.
    - Preserve the checkpoint invariant: when a file is edited a *second* time within the same run, `WorkspaceCheckpointStore` still recomputes the cumulative diff against the run's original `before` image (loaded from `Before` or `ObjectStore`).

### 2. Watcher-Backed Permissions, Cached `EffectivePolicy`, and Zero-Allocation `PermissionMatching`

- **Targets**:
  - `Maieutics/Permissions/WorkspacePermissionProfileStore.cs` (`GetProfile`)
  - `Maieutics/Permissions/PermissionAcquisition.cs` (`PermissionPolicyAcquirer.Acquire`, `PermissionOverrideRegistry.ReleaseChildScope`)
  - `Maieutics/Permissions/PermissionLayers.cs` (`PermissionLayerStore.Build`, `EffectivePolicy`)
  - `Maieutics/Permissions/PermissionMatching.cs` (`MatchesAny`, `MatchesPath`, `NormalizeLexically`)
- **Current behavior**:
  - Every tool call runs `Directory.Exists`, `IsReparsePoint(parent)`, `File.Exists`, `IsReparsePoint(path)`, and `new FileInfo(path)` synchronously under `_gate`, rebuilds `EffectivePolicy`, expands all variables, and in `MatchesAny` repeatedly normalizes both `pattern` and `value` and allocates `pattern + Path.DirectorySeparatorChar` on every loop iteration.
  - `PermissionOverrideRegistry.ReleaseChildScope` does not clean `_childSnapshotOrder`, and top-level session entries in `_overrides` are never pruned when sessions are deleted/evicted.
- **Target design**:
  - **Watcher-backed `WorkspacePermissionProfileStore`**:
    - Maintain a per-workspace `FileSystemWatcher` (respecting `DOTNET_USE_POLLING_FILE_WATCHER` / fallback to bounded-interval stat check when watchers are unavailable) on the workspace config directory watching `permissions.json` (and parent directory creation/rename).
    - Increment a monotonic `ProfileVersion` on change notification and perform file validation/reloading lazily on next read outside the read fast-path lock, retaining last-known-good profile on unreadable/invalid files.
  - **Cache pre-normalized `EffectivePolicy`**:
    - Maintain monotonic version counters on runtime config layers, workspace permission profile store, and `PermissionOverrideRegistry`.
    - Cache built immutable `EffectivePolicy` instances keyed by `(configVersion, workspaceRoot, workspaceProfileVersion, sessionOverrideVersion, preset, baselineKind)` (bounded LRU, e.g., 64 entries).
    - Pre-normalize every `PathBoundary` pattern once during `PermissionLayerStore.Build` (separators normalized, lexically collapsed, trailing separator trimmed except filesystem root).
  - **Zero-allocation `PermissionMatching.MatchesAny`**:
    - Normalize the candidate `value` **once** before the pattern loop.
    - Match against pre-normalized patterns using `ReadOnlySpan<char>` prefix + separator boundary checks (`normalizedValue.Length == pattern.Length` or `normalizedValue[pattern.Length] == Path.DirectorySeparatorChar` when `normalizedValue.AsSpan().StartsWith(pattern, comparison)`), eliminating all per-iteration string allocations while preserving exact lexical `..` collapse and symlink-free semantics.
  - **Bound `PermissionOverrideRegistry`**: Prune `_childSnapshotOrder` in `ReleaseChildScope` and remove session entries in `_overrides` on session deletion/eviction.

### 3. Watcher-Backed `WorkspaceCompatibilityAssets`, Unified Frontmatter Parser, and Native Plugin Discovery Boundary

- **Targets**:
  - `Maieutics/Compatibility/WorkspaceCompatibilityAssets.cs` (`Load`, `ComputeStamp`)
  - `Maieutics/Compatibility/CompatibilityAdapters.cs` (`AugmentNativeDescriptor`)
  - `Maieutics/Compatibility/MarkdownFrontmatter.cs` & `Maieutics/Skills/SkillFrontmatter.cs`
- **Current behavior**:
  - Every `WorkspaceCompatibilityAssets.Load` call executes `ComputeStamp` synchronously across up to 7 directories and 3 files.
  - `AugmentNativeDescriptor` scans undeclared `skills/` and `.claude/skills/` directories on native `maieutics.json` plugins even when `options.MarkdownAssets` is `false`.
  - `SkillFrontmatter` (245 lines) and `MarkdownFrontmatter` (306 lines) duplicate `---`-fenced YAML-subset frontmatter parsing.
- **Target design**:
  - **Watcher-backed compatibility cache**:
    - Convert `WorkspaceCompatibilityAssets` from a static poll-every-call cache into a managed service (or watcher-backed cache with bounded workspace capacity and disposal) watching `.agents/`, `.claude/`, and `.cursor/rules/` (with safe fallback when directories do not exist yet, watching the workspace root for directory creation, and respecting `DOTNET_USE_POLLING_FILE_WATCHER`).
    - Expose `Load` as an `O(1)` lock-free / short-lock cache hit when no watcher event has invalidated the workspace's dirty flag.
  - **Enforce explicit declaration boundary for native plugins**:
    - Restrict `AugmentNativeDescriptor`'s implicit `skills/` and `.claude/skills/` discovery so native `maieutics.json` plugins never silently load undeclared files when `options.MarkdownAssets` is `false` (and ensure any explicitly opted-in compatibility assets are reflected in `PluginDeclarationFingerprint`). Verify existing compatibility tests and document any opt-in semantics in `docs/contracts/` if changed.
  - **Consolidate frontmatter parsing**:
    - Extract a shared internal `FrontmatterParser` supporting explicit `Strict` (rejecting indented lines, supporting lists — for `MarkdownFrontmatter`) and `Permissive` (ignoring unknown/nested keys — for `SkillFrontmatter`) modes, eliminating ~200+ lines of duplicate parsing logic while keeping existing behavior byte-for-byte compatible.

### 4. `SkillDirectoryDiscovery`, `McpResourceTemplateMatcher`, `TerminalRegistry`, and `PromptOrchestrator`

- **Targets**:
  - `Maieutics/Skills/SkillDirectoryDiscovery.cs` (`FindSkillFile`)
  - `Maieutics/Mcp/McpResourceCatalog.cs` (`McpResourceTemplateMatcher`)
  - `Maieutics/Execution/TerminalRegistry.cs`
  - `Maieutics/Execution/WorkspaceGitStatus.cs` (`ReadBoundedAsync`)
  - `Maieutics/Prompts/PromptOrchestrator.cs` & `Maieutics/Prompts/PromptContributors.cs` (`SubagentProfilesPromptContributor`, `PluginPromptContributor`)
- **Target design**:
  - **`SkillDirectoryDiscovery.FindSkillFile`**: Replace `Directory.EnumerateFiles(directory)` (which iterates every source file in large repositories) with `Directory.EnumerateFiles(directory, "SKILL.md", new EnumerationOptions { MatchCasing = MatchCasing.CaseSensitive })` (with exact filename verification on case-insensitive OSes where needed) so directories with thousands of files are scanned in `O(1)` entries.
  - **`McpResourceTemplateMatcher`**:
    - Cache tokenized template segments per template string (bounded cache or attached to the compiled template entry).
    - Add a `(tokenIndex, charIndex)` visited bitset/boolean table to `Match` so multi-`{+var}` templates execute in worst-case `O(T * N)` instead of exponential backtracking.
  - **`TerminalRegistry` lifecycle cleanup**:
    - Subscribe `TerminalRegistry` to the session deletion and LRU eviction lifecycle hook (from Agent Runtime optimization): on session deletion, terminate and dispose all terminals owned by that session; on session LRU eviction, terminate/dispose idle exited terminals (and enforce an optional per-host terminal cap/idle TTL without interrupting active runs).
  - **`WorkspaceGitStatus.ReadBoundedAsync`**: Rent the `char[8192]` read buffer from `ArrayPool<char>.Shared`.
  - **`PromptOrchestrator` & contributors**:
    - Execute independent async `IPromptContributor.CollectAsync` calls concurrently via `Task.WhenAll`, then merge outputs in the exact deterministic canonical order (`Phase -> EffectivePriority -> SourceKind -> Source -> Name`).
    - Remove the duplicate `MatchesPaths(context.WorkspaceFilePaths)` evaluation in `PluginPromptContributor.CollectAsync` (keep the single authoritative check in `PromptOrchestrator.ComposeAsync`).
    - Deduplicate `SubagentProfilesPromptContributor.IsActive` + `CollectAsync` so workspace subagent profiles are snapshotted once per turn instead of twice.

---

## Invariants and Guardrails

- **Checkpoint safety**: SQLite/IO failure during checkpoint persistence must still mark the checkpoint incomplete without failing the file-edit tool; restoring a multi-edit file must still restore the run's original `before` bytes.
- **Permission security**: Capture-once-per-owning-scope immutability of `EffectivePolicy` must remain intact; lexical `..` collapse must never resolve symlinks; invalid or unreadable `permissions.json` must retain last-known-good policy; workspace-root path confinement and CodeQL traversal checks must remain strict.
- **Watcher portability**: File watchers must honor `DOTNET_USE_POLLING_FILE_WATCHER`, handle missing/created directories without throwing, and dispose cleanly on host shutdown.
- **Deterministic prompt ordering**: Concurrent prompt contributor execution must produce byte-identical prompt output and identical `PromptCompositionReport` ordering to sequential execution.
- **Static analysis**: Zero InspectCode warnings, CodeQL clean, no `!`, `System.Threading.Lock` only.

---

## Verification and Test Plan

### Targeted Tests to Add / Update

1. **`WorkspaceCheckpoints` & `WorkspaceChangeJournal` tests**:
   - Verify `MutableFile.Before` is null after `PersistBeforeImagesLocked` succeeds and that checkpoint restore still restores original bytes from `ObjectStore`.
   - Multi-edit same-file test verifying second edit computes diff against original run `before` loaded from `ObjectStore`.
   - Ephemeral mode global byte-cap eviction test.
   - Multi-file run test verifying per-edit upsert updates only the modified file row.
2. **Permissions & Compatibility tests**:
   - `PermissionMatching` tests verifying exact parity on edge cases (root paths, trailing separators, `..` traversal, case sensitivity on macOS/Windows vs Linux).
   - `WorkspacePermissionProfileStore` & `WorkspaceCompatibilityAssets` tests verifying cache hit avoids repeated FS scans and file/directory edits invalidate promptly.
   - `FrontmatterParser` tests covering both strict (`MarkdownFrontmatter`) and permissive (`SkillFrontmatter`) edge cases.
3. **MCP, Skills, Terminals & Prompts tests**:
   - `McpResourceTemplateMatcher` pathological test with 5 consecutive `{+var}` segments on a long non-matching URI completing in < 10 ms.
   - `TerminalRegistry` session deletion / eviction cleanup test verifying PTY children are terminated without affecting other sessions.
   - `PromptOrchestrator` deterministic ordering test with out-of-order completing async contributors.

### Verification Commands

```bash
dotnet build Maieutics.slnx -warnaserror
dotnet test Maieutics.Product.Tests/Maieutics.Product.Tests.csproj --filter "FullyQualifiedName~Checkpoint|FullyQualifiedName~Permission|FullyQualifiedName~Compatibility|FullyQualifiedName~Skill|FullyQualifiedName~Mcp|FullyQualifiedName~Terminal|FullyQualifiedName~Prompt"
dotnet format Maieutics.slnx --verify-no-changes
```

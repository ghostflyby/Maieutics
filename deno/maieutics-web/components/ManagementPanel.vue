<script setup lang="ts">
import { pluginApprovalActive, pluginPagePath } from "../../maieutics-frontend/pluginPage.ts";
import {
  attachPluginPageBridge,
  type PluginPageBridgeHandle,
  type PluginPageTheme,
} from "../../maieutics-output-client/pluginPageBridge.ts";
import { onScopeDispose, ref, shallowRef, watch } from "vue";
import { type ConversationLocalizer, PluginSettingsForm, UiIcon } from "../../maieutics-ui/mod.ts";
import {
  type ApprovalEntry,
  type CheckpointReview,
  type CheckpointSummary,
  type DeclarationItem,
  type FileChange,
  type FileReview,
  managementClient,
  type ManagementRequest,
  type ManagementSnapshot,
  type PermissionPatternInput,
  type PermissionReport,
  type PermissionUpdate,
  type PluginDeclaration,
  type SandboxStatus,
} from "../../maieutics-frontend/frontendManagement.ts";
import {
  type BrowserMessage,
  defaultLocalizer,
  formatMessage,
  type Localizer,
} from "../localize.ts";
import { safeError } from "../session.ts";

const props = defineProps<{
  sessionId: string;
  request: ManagementRequest;
  mode: "status" | "changes";
  runId?: string;
  onFork?: (id: string) => void;
  localize?: Localizer;
  localizeShared?: ConversationLocalizer;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const owner = new AbortController();
onScopeDispose(() => owner.abort());
const client = () => managementClient(props.request, props.sessionId, owner.signal);

const snapshot = shallowRef<ManagementSnapshot>();
const permissions = shallowRef<PermissionReport>();
const approvals = shallowRef<ApprovalEntry[]>();
const sandbox = shallowRef<SandboxStatus>();
const presetDraft = ref("");
const allowKind = ref("read");
const allowPattern = ref("");
const denyKind = ref("write");
const denyPattern = ref("");
const plugin = shallowRef<PluginDeclaration>();
const pages = shallowRef(new Map<string, string>());
const activePage = shallowRef<{ id: string; name: string; url: string }>();
const activePageFrame = ref<HTMLIFrameElement>();
let activePageBridge: PluginPageBridgeHandle | undefined;
let themeObserver: MutationObserver | undefined;
const currentHostTheme = (): PluginPageTheme => {
  const root = document.querySelector<HTMLElement>(".mweb-application");
  const mode = root?.dataset.theme ?? document.documentElement.dataset.theme;
  if (mode === "high-contrast") return "high-contrast";
  if (mode === "dark") return "dark";
  if (mode === "light") return "light";
  return globalThis.matchMedia?.("(prefers-color-scheme: dark)").matches ? "dark" : "light";
};
const closePluginPage = (reason = "plugin_page_closed") => {
  themeObserver?.disconnect();
  themeObserver = undefined;
  activePageBridge?.revoke(reason);
  activePageBridge = undefined;
  activePage.value = undefined;
};
const openPluginPage = (id: string, name: string) => {
  const url = pages.value.get(id);
  if (!url) return;
  if (activePage.value?.id === id) {
    closePluginPage("plugin_page_closed");
    return;
  }
  closePluginPage("plugin_page_switched");
  activePage.value = { id, name, url };
};
watch(
  [activePageFrame, activePage],
  ([frame, current]) => {
    themeObserver?.disconnect();
    themeObserver = undefined;
    activePageBridge?.dispose();
    activePageBridge = undefined;
    if (!frame || !current) return;
    const bridge = attachPluginPageBridge(frame, {
      pluginId: current.id,
      sessionId: props.sessionId,
      theme: currentHostTheme(),
      signal: owner.signal,
    });
    activePageBridge = bridge;
    const root = document.querySelector<HTMLElement>(".mweb-application") ??
      document.documentElement;
    themeObserver = new MutationObserver(() => {
      bridge.updateState({ theme: currentHostTheme() });
    });
    themeObserver.observe(root, { attributes: true, attributeFilter: ["data-theme"] });
  },
  { flush: "post" },
);
watch(
  () => props.sessionId,
  (sessionId) => {
    activePageBridge?.updateState({ sessionId });
  },
);
onScopeDispose(() => closePluginPage("plugin_page_unmounted"));
const loadPages = async () => {
  const result = await props.request<
    { plugins: { id: string; pageUrl?: string; approvalState: string }[] }
  >(
    `/v1/plugins?sessionId=${encodeURIComponent(props.sessionId)}`,
    owner.signal,
  );
  const links = new Map<string, string>();
  for (const item of result.plugins ?? []) {
    const path = pluginPagePath(item.pageUrl, item.id);
    if (pluginApprovalActive(item.approvalState) && path) links.set(item.id, path);
  }
  pages.value = links;
  if (activePage.value && !links.has(activePage.value.id)) {
    closePluginPage("plugin_approval_revoked");
  }
};
const files = shallowRef<FileChange[]>();
const file = shallowRef<FileReview>();
const checkpoints = shallowRef<CheckpointSummary[]>();
const checkpoint = shallowRef<CheckpointReview>();
const sources = shallowRef<string[]>();
const discoverySource = ref("");
const discoveryNotice = ref("");
const projectPath = ref("");
const projectAlias = ref("");
const notice = ref<BrowserMessage>("");
const busy = ref(false);
let operationId = 0;

const run = async (work: (activeClient: ReturnType<typeof client>) => Promise<void>) => {
  if (busy.value) return;
  const current = ++operationId;
  const activeClient = client();
  busy.value = true;
  notice.value = "";
  try {
    await work(activeClient);
  } catch (error) {
    if (!owner.signal.aborted && current === operationId) {
      notice.value = safeError(error);
    }
  } finally {
    if (current === operationId) busy.value = false;
  }
};

const reload = () => {
  operationId++;
  busy.value = false;
  snapshot.value = undefined;
  plugin.value = undefined;
  files.value = undefined;
  file.value = undefined;
  checkpoints.value = undefined;
  checkpoint.value = undefined;
  return run(async (activeClient) => {
    if (props.mode === "status") {
      const [state, report, remembered, sandboxStatus] = await Promise.all([
        activeClient.status(),
        activeClient.permissions(),
        activeClient.approvals(),
        activeClient.sandbox(),
      ]);
      snapshot.value = state;
      await loadPages();
      permissions.value = report;
      presetDraft.value = report.preset;
      approvals.value = remembered.approvals;
      sandbox.value = sandboxStatus;
      sources.value = await props.request<string[]>("/v1/model/sources", owner.signal);
      if (!sources.value.includes(discoverySource.value)) {
        discoverySource.value = sources.value[0] ?? "";
      }
      plugin.value = undefined;
    } else {
      const [changes, checkpointList] = await Promise.all([
        activeClient.changes(props.runId),
        activeClient.checkpoints(props.runId),
      ]);
      files.value = changes;
      checkpoints.value = checkpointList;
      file.value = undefined;
      checkpoint.value = undefined;
    }
  });
};

watch(
  [() => props.sessionId, () => props.mode, () => props.runId, () => props.request],
  () => void reload(),
  { immediate: true },
);

const formatDeclaration = (entry: DeclarationItem) =>
  [entry.kind, entry.name, entry.value].filter(Boolean).join(" · ");

const discoverModels = () => {
  const source = discoverySource.value;
  if (!source) return;
  void run(async () => {
    const groups = await props.request<
      { sourceId: string; provider: string; failure?: string; models: { id: string }[] }[]
    >(
      `/v1/model/sources/${encodeURIComponent(source)}/discover`,
      owner.signal,
      "POST",
    );
    const discovered = groups.reduce((total, group) => total + group.models.length, 0);
    discoveryNotice.value = t("discoveredModels", discovered);
  });
};

const mountProject = () => {
  const path = projectPath.value.trim();
  const workspaceRoot = snapshot.value?.workspaceRoot;
  if (path.length === 0 || !workspaceRoot) return;
  void run(async (activeClient) => {
    await activeClient.mountWorkspaceProject(
      workspaceRoot,
      path,
      projectAlias.value.trim() || undefined,
    );
    snapshot.value = await activeClient.status();
    projectPath.value = "";
    projectAlias.value = "";
  });
};

const unmountProject = (name: string) => {
  const workspaceRoot = snapshot.value?.workspaceRoot;
  if (!workspaceRoot || !confirm(t("confirmUnmountProject", name))) return;
  void run(async (activeClient) => {
    await activeClient.unmountWorkspaceProject(workspaceRoot, name);
    snapshot.value = await activeClient.status();
  });
};

const reloadMcp = () => {
  void run(async (activeClient) => {
    snapshot.value = await activeClient.reloadMcp();
  });
};

const openPlugin = (id: string) => {
  void run(async (activeClient) => {
    plugin.value = undefined;
    plugin.value = await activeClient.declaration(id);
  });
};

const savePluginSettings = async (pluginId: string, settings: Record<string, unknown>) => {
  const activeClient = client();
  await activeClient.updatePluginSettings(pluginId, settings);
  snapshot.value = await activeClient.status();
};

const approvePlugin = (selected: PluginDeclaration) => {
  if (!confirm(t("confirmApproveDeclaration", selected.name))) return;
  void run(async (activeClient) => {
    plugin.value = await activeClient.approve(selected);
    await loadPages();
    snapshot.value = await activeClient.status();
  });
};

const applyPermissions = (update: PermissionUpdate) => {
  void run(async (activeClient) => {
    const report = await activeClient.updatePermissions(update);
    permissions.value = report;
    presetDraft.value = report.preset;
    snapshot.value = await activeClient.status();
  });
};

const addPermissionRule = (deny: boolean) => {
  const kind = (deny ? denyKind : allowKind).value;
  const pattern = (deny ? denyPattern : allowPattern).value.trim();
  if (pattern.length === 0) return;
  const input: PermissionPatternInput = { kind, pattern };
  applyPermissions({ session: deny ? { deny: [input] } : { allow: [input] } });
  if (deny) denyPattern.value = "";
  else allowPattern.value = "";
};

const clearPermissionOverride = () => {
  if (!confirm(t("confirmClearSessionPermissions"))) return;
  applyPermissions({ session: { clear: true } });
};

const revokeApproval = (entry: ApprovalEntry) => {
  if (!confirm(t("confirmRevokeApproval", entry.tool))) return;
  void run(async (activeClient) => {
    await activeClient.revokeApproval(entry.id);
    approvals.value = approvals.value?.filter((item) => item.id !== entry.id);
  });
};

const revokePlugin = (id: string, name: string) => {
  if (!confirm(t("confirmRevokePluginApproval", name))) return;
  if (activePage.value?.id === id) closePluginPage("plugin_approval_revoked");
  void run(async (activeClient) => {
    plugin.value = await activeClient.revokePlugin(id);
    await loadPages();
    snapshot.value = await activeClient.status();
  });
};

const openFileReview = (id: string) => {
  void run(async (activeClient) => {
    file.value = undefined;
    file.value = await activeClient.review(id);
  });
};

const revertFile = (review: FileReview) => {
  if (!confirm(t("confirmRevertChange", review.file.path))) return;
  void run(async (activeClient) => {
    const updated = await activeClient.revert(review.file);
    file.value = { ...review, file: updated };
    files.value = files.value?.map((entry) => entry.id === updated.id ? updated : entry);
  });
};

const openCheckpoint = (id: string) => {
  void run(async (activeClient) => {
    checkpoint.value = undefined;
    checkpoint.value = await activeClient.reviewCheckpoint(id);
  });
};

const restoreCheckpoint = (review: CheckpointReview, fork = false) => {
  const openFork = props.onFork;
  if (fork && !openFork) return;
  if (
    !confirm(t(
      fork ? "confirmRestoreCheckpointAndFork" : "confirmRestoreCheckpoint",
      review.checkpoint.runId.slice(0, 8),
    ))
  ) return;
  void run(async (activeClient) => {
    if (fork) {
      const created = await activeClient.forkCheckpoint(review.checkpoint);
      if (!owner.signal.aborted) openFork?.(created.id);
      return;
    }
    const restored = await activeClient.restoreCheckpoint(review.checkpoint);
    checkpoint.value = { ...review, checkpoint: restored.checkpoint, git: restored.git };
    checkpoints.value = checkpoints.value?.map((entry) =>
      entry.id === restored.checkpoint.id ? restored.checkpoint : entry
    );
  });
};
</script>

<template>
  <section
    class="mweb-management"
    :aria-label="mode === 'status' ? t('kernelStatus') : t('fileChanges')"
  >
    <header class="mweb-management-header">
      <h2>{{ mode === "status" ? t("kernelStatus") : t("fileChanges") }}</h2>
      <button
        type="button"
        class="mweb-ghost"
        :disabled="busy"
        @click="void reload()"
      ><UiIcon name="refresh" :size="13" />{{ t("refresh") }}</button>
    </header>
    <p v-if="busy" role="status" class="mweb-muted">{{ t("loading") }}</p>
    <p v-if="notice" role="alert" class="mweb-error">{{ formatMessage(t, notice) }}</p>

    <template v-if="snapshot">
      <p>
        {{
          t(
            "configurationSummary",
            snapshot.configurationVersion,
            snapshot.reloadOutcome,
            snapshot.reloadAttempt,
          )
        }}
      </p>
      <p>
        {{
          t(
            "nextModelSummary",
            snapshot.profile.effectiveProfileId ?? t("unavailable"),
            snapshot.profile.overrideProfileId ?? t("defaultProfile"),
          )
        }}
      </p>
      <p class="mweb-detail-meta">{{ snapshot.workspaceRoot }}</p>

      <section class="mweb-management-group">
        <h3>{{ t("projects") }}</h3>
        <ul v-if="snapshot.projects.length">
          <li v-for="project in snapshot.projects" :key="project.path">
            <span>{{ `${project.name} · ${project.state} · ${project.path}` }}</span>
            <button
              type="button"
              class="mweb-ghost"
              :disabled="busy"
              @click="unmountProject(project.name)"
            >{{ t("unmountProject") }}</button>
          </li>
        </ul>
        <p v-else class="mweb-muted">{{ t("none") }}</p>
        <div class="mweb-permission-form">
          <input
            v-model="projectPath"
            :disabled="busy"
            :placeholder="t('projectPath')"
          />
          <input
            v-model="projectAlias"
            :disabled="busy"
            :placeholder="t('projectAlias')"
          />
          <button
            type="button"
            :disabled="busy || projectPath.trim().length === 0"
            @click="mountProject"
          >{{ t("mountProject") }}</button>
        </div>
      </section>

      <section class="mweb-management-group">
        <h3>{{ t("mcpServers") }}</h3>
        <ul v-if="snapshot.mcp.length">
          <li v-for="server in snapshot.mcp" :key="server.id">
            {{
              t(
                "mcpServerSummary",
                server.id,
                server.state,
                server.availableTools,
                server.totalTools,
              )
            }}
          </li>
        </ul>
        <p v-else class="mweb-muted">{{ t("none") }}</p>
        <button
          type="button"
          class="mweb-ghost"
          :disabled="busy"
          @click="reloadMcp"
        >{{ t("reloadMcpServers") }}</button>
      </section>

      <section v-if="sources?.length" class="mweb-management-group">
        <h3>{{ t("modelDiscovery") }}</h3>
        <div class="mweb-permission-form">
          <select v-model="discoverySource" :disabled="busy">
            <option v-for="source in sources" :key="source" :value="source">{{ source }}</option>
          </select>
          <button
            type="button"
            :disabled="busy || !discoverySource"
            @click="discoverModels"
          >{{ t("discoverModels") }}</button>
        </div>
        <p v-if="discoveryNotice" role="status" class="mweb-muted">{{ discoveryNotice }}</p>
      </section>

      <section class="mweb-management-group">
        <h3>{{ t("permissions") }}</h3>
        <p v-if="permissions">
          {{ t("permissionPresetSummary", permissions.preset, permissions.configuredPreset) }}
          <span v-if="permissions.presetOverridden"> · {{ t("permissionPresetOverridden") }}</span>
        </p>
        <label>
          {{ t("permissionPreset") }}
          <select v-model="presetDraft" :disabled="busy">
            <option value="read-only">{{ t("permissionReadOnly") }}</option>
            <option value="workspace-write">{{ t("permissionWorkspaceWrite") }}</option>
            <option value="full-access">{{ t("permissionFullAccess") }}</option>
          </select>
        </label>
        <button
          type="button"
          class="mweb-ghost"
          :disabled="busy || !permissions || presetDraft === permissions.preset"
          @click="applyPermissions({ preset: presetDraft })"
        >{{ t("permissionApplyPreset") }}</button>
        <p class="mweb-detail-meta">
          {{ permissions?.hasSessionOverride ? t("permissionSessionOverride") : t("permissionNoSessionOverride") }}
        </p>
        <ul v-if="permissions?.rules.length">
          <li v-for="rule in permissions.rules" :key="rule.kind">
            <strong>{{ rule.kind }}</strong>
            <span v-if="rule.allowAll"> · {{ t("all") }}</span>
            <span v-if="rule.denyAll"> · {{ t("permissionDenyAll") }}</span>
            <div v-for="pattern in rule.allow" :key="`allow-${rule.kind}-${pattern.pattern}`">
              + {{ pattern.pattern }} ({{ pattern.sources.join(", ") }})
            </div>
            <div v-for="pattern in rule.deny" :key="`deny-${rule.kind}-${pattern.pattern}`">
              − {{ pattern.pattern }} ({{ pattern.sources.join(", ") }})
            </div>
          </li>
        </ul>
        <p v-else class="mweb-muted">{{ t("none") }}</p>
        <div class="mweb-permission-form">
          <select v-model="allowKind" :disabled="busy">
            <option value="read">{{ t("permissionKindRead") }}</option>
            <option value="write">{{ t("permissionKindWrite") }}</option>
            <option value="net">{{ t("permissionKindNet") }}</option>
            <option value="env">{{ t("permissionKindEnv") }}</option>
            <option value="run">{{ t("permissionKindRun") }}</option>
            <option value="ffi">{{ t("permissionKindFfi") }}</option>
            <option value="sys">{{ t("permissionKindSys") }}</option>
            <option value="import">{{ t("permissionKindImport") }}</option>
            <option value="instructions">{{ t("permissionKindInstructions") }}</option>
          </select>
          <input v-model="allowPattern" :disabled="busy" :placeholder="t('permissionPattern')" />
          <button type="button" :disabled="busy" @click="addPermissionRule(false)">
            {{ t("permissionAllow") }}
          </button>
        </div>
        <div class="mweb-permission-form">
          <select v-model="denyKind" :disabled="busy">
            <option value="read">{{ t("permissionKindRead") }}</option>
            <option value="write">{{ t("permissionKindWrite") }}</option>
            <option value="net">{{ t("permissionKindNet") }}</option>
            <option value="env">{{ t("permissionKindEnv") }}</option>
            <option value="run">{{ t("permissionKindRun") }}</option>
            <option value="ffi">{{ t("permissionKindFfi") }}</option>
            <option value="sys">{{ t("permissionKindSys") }}</option>
            <option value="import">{{ t("permissionKindImport") }}</option>
            <option value="instructions">{{ t("permissionKindInstructions") }}</option>
          </select>
          <input v-model="denyPattern" :disabled="busy" :placeholder="t('permissionPattern')" />
          <button type="button" :disabled="busy" @click="addPermissionRule(true)">
            {{ t("permissionDeny") }}
          </button>
        </div>
        <button
          type="button"
          class="mweb-ghost"
          :disabled="busy || !permissions?.hasSessionOverride"
          @click="clearPermissionOverride"
        >{{ t("permissionClearSession") }}</button>
      </section>

      <section class="mweb-management-group">
        <h3>{{ t("sandbox") }}</h3>
        <p v-if="sandbox">
          {{ t("sandboxSummary", sandbox.mode, sandbox.readMode ?? t("unavailable"), sandbox.launcher ?? t("none")) }}
        </p>
        <p v-if="sandbox" class="mweb-detail-meta">{{ sandbox.detail }}</p>
        <p v-if="sandbox?.writableRoots.length" class="mweb-detail-meta">
          {{ t("sandboxWritableRoots") }}: {{ sandbox.writableRoots.join(", ") }}
        </p>
        <p v-if="sandbox?.protectedReadPaths.length" class="mweb-detail-meta">
          {{ t("sandboxProtectedPaths") }}: {{ sandbox.protectedReadPaths.join(", ") }}
        </p>
      </section>

      <section class="mweb-management-group">
        <h3>{{ t("approvals") }}</h3>
        <ul v-if="approvals?.length">
          <li v-for="entry in approvals" :key="entry.id">
            <span>
              {{ entry.tool }}{{ entry.classification?.destructive ? ` · ${t("permissionDestructive")}` : "" }}{{ entry.scope ? ` · ${entry.scope.kind}: ${entry.scope.value}` : "" }}
            </span>
            <button
              type="button"
              class="mweb-ghost"
              :disabled="busy"
              @click="revokeApproval(entry)"
            >{{ t("approvalRevoke") }}</button>
          </li>
        </ul>
        <p v-else class="mweb-muted">{{ t("noApprovals") }}</p>
      </section>

      <section class="mweb-management-group">
        <h3>{{ t("plugins") }}</h3>
        <p class="mweb-detail-meta">{{ snapshot.pluginHostState }}</p>
        <ul>
          <li v-for="entry in snapshot.plugins" :key="entry.id">
            <button
              type="button"
              :disabled="busy"
              @click="openPlugin(entry.id)"
            >{{ `${entry.name} · ${entry.state}` }}</button>
            <button
              v-if="pages.has(entry.id)"
              type="button"
              class="mweb-ghost"
              :disabled="busy"
              @click="openPluginPage(entry.id, entry.name)"
            >{{ activePage?.id === entry.id ? t("closePluginPage") : t("openPluginPage") }}</button>
            <a
              v-if="pages.has(entry.id)"
              :href="pages.get(entry.id)"
              target="_blank"
              rel="noopener noreferrer"
            >{{ t("openPluginPageExternal") }}</a>
            <button
              v-if="entry.state === 'Approved'"
              type="button"
              class="mweb-ghost"
              :disabled="busy"
              @click="revokePlugin(entry.id, entry.name)"
            >{{ t("revokePluginApproval") }}</button>
            <details
              v-if="(entry.state === 'Approved' || entry.state === 'BuiltIn') && entry.settingsSchema"
              class="mweb-plugin-settings"
            >
              <summary>{{ t("pluginSettings") }}</summary>
              <PluginSettingsForm
                :schema="entry.settingsSchema"
                :settings="entry.settings ?? {}"
                :busy="busy"
                :localize="localizeShared"
                :on-submit="(settings) => savePluginSettings(entry.id, settings)"
              />
            </details>
          </li>
        </ul>
        <div v-if="activePage" class="mweb-plugin-page-host">
          <header class="mweb-plugin-page-header">
            <strong>{{ activePage.name }}</strong>
            <button
              type="button"
              class="mweb-ghost"
              @click="closePluginPage('plugin_page_closed')"
            >{{ t("closePluginPage") }}</button>
          </header>
          <iframe
            ref="activePageFrame"
            class="mweb-plugin-page-frame"
            :title="activePage.name"
            :src="activePage.url"
            sandbox="allow-scripts"
            referrerpolicy="no-referrer"
          />
        </div>
      </section>

      <section
        v-if="snapshot.pluginRecommendations?.length"
        class="mweb-management-group"
      >
        <h3>{{ t("recommendedPlugins") }}</h3>
        <ul>
          <li
            v-for="recommendation in snapshot.pluginRecommendations"
            :key="`${recommendation.pluginId ?? recommendation.name}:${recommendation.source}`"
          >
            {{ recommendation.name }} ·
            <code>{{ recommendation.source }}</code>
            <template v-if="recommendation.ref"> @ {{ recommendation.ref }}</template>
            · {{
              recommendation.installed
                ? (recommendation.approved ? t("installedApproved") : t("installedPendingApproval"))
                : t("notInstalled")
            }}
            <template v-if="recommendation.rationale"> · {{ recommendation.rationale }}</template>
          </li>
        </ul>
        <div v-if="activePage" class="mweb-plugin-page-host">
          <header class="mweb-plugin-page-header">
            <strong>{{ activePage.name }}</strong>
            <button
              type="button"
              class="mweb-ghost"
              @click="closePluginPage('plugin_page_closed')"
            >{{ t("closePluginPage") }}</button>
          </header>
          <iframe
            ref="activePageFrame"
            class="mweb-plugin-page-frame"
            :title="activePage.name"
            :src="activePage.url"
            sandbox="allow-scripts"
            referrerpolicy="no-referrer"
          />
        </div>
      </section>
    </template>

    <section v-if="plugin" class="mweb-management-review"
      :aria-label="t('pluginDeclarationReview')">
      <h3>{{ plugin.name }}</h3>
      <p class="mweb-detail-meta">{{ t("proposedFingerprint", plugin.fingerprint) }}</p>
      <section class="mweb-management-group">
        <h3>{{ t("proposedDeclaration") }}</h3>
        <ul v-if="plugin.proposed.length">
          <li v-for="(entry, index) in plugin.proposed" :key="`prop-${index}`">
            {{ formatDeclaration(entry) }}
          </li>
        </ul>
        <p v-else class="mweb-muted">{{ t("none") }}</p>
      </section>
      <p
        class="mweb-detail-meta">{{ t("approvedFingerprint", plugin.approvedFingerprint ?? t("none")) }}</p>
      <section v-if="plugin.approved" class="mweb-management-group">
        <h3>{{ t("approvedDeclaration") }}</h3>
        <ul v-if="plugin.approved.length">
          <li v-for="(entry, index) in plugin.approved" :key="`appr-${index}`">
            {{ formatDeclaration(entry) }}
          </li>
        </ul>
        <p v-else class="mweb-muted">{{ t("none") }}</p>
      </section>
      <button
        v-if="plugin.state === 'PendingApproval'"
        type="button"
        class="mweb-primary"
        :disabled="busy"
        @click="approvePlugin(plugin)"
      >{{ t("approveDeclaration") }}</button>
    </section>

    <ul v-if="files?.length" class="mweb-file-list">
      <li v-for="entry in files" :key="entry.id">
        <button
          type="button"
          class="mweb-ghost"
          :disabled="busy"
          @click="openFileReview(entry.id)"
        >{{ `${entry.path} · ${t("runLabel", entry.runId.slice(0, 8))}${entry.reverted ? t("revertedSuffix") : ""}` }}</button>
      </li>
    </ul>
    <p v-else-if="files" class="mweb-muted">{{ t("noTrackedEdits") }}</p>

    <section v-if="checkpoints?.length" class="mweb-management-section">
      <h3>{{ t("checkpoints") }}</h3>
      <ul class="mweb-file-list">
        <li v-for="entry in checkpoints" :key="entry.id">
          <button
            type="button"
            class="mweb-ghost"
            :disabled="busy"
            @click="openCheckpoint(entry.id)"
          >{{
            t(
              "checkpointSummary",
              entry.runId.slice(0, 8),
              entry.fileCount,
              entry.totalBytes,
              entry.restored ? t("checkpointRestored") : t("checkpointCaptured"),
            )
          }}</button>
        </li>
      </ul>
      <p v-if="checkpoints.some((entry) => !entry.complete)" class="mweb-muted">
        {{ t("checkpointIncomplete") }}
      </p>
    </section>
    <p v-else-if="checkpoints" class="mweb-muted">{{ t("noCheckpoints") }}</p>

    <section v-if="checkpoint" class="mweb-management-review" :aria-label="t('checkpoints')">
      <h3>{{ t("checkpointSummary", checkpoint.checkpoint.runId.slice(0, 8), checkpoint.checkpoint.fileCount, checkpoint.checkpoint.totalBytes, checkpoint.checkpoint.restored ? t("checkpointRestored") : t("checkpointCaptured")) }}</h3>
      <p v-if="checkpoint.checkpoint.incompleteReason" class="mweb-muted">
        {{ t("checkpointIncompleteReason", checkpoint.checkpoint.incompleteReason) }}
      </p>
      <section v-if="checkpoint.git" class="mweb-management-group">
        <h3>{{ t("gitStatus") }}</h3>
        <p v-if="!checkpoint.git.available" class="mweb-muted">
          {{ t("gitUnavailable", checkpoint.git.detail ?? t("unavailable")) }}
        </p>
        <p v-else-if="checkpoint.git.repositories.length === 0" class="mweb-muted">
          {{ t("gitNoRepository") }}
        </p>
        <ul v-else>
          <li v-for="repository in checkpoint.git.repositories" :key="repository.root">
            {{ `${repository.name} · ${repository.clean ? t("gitClean") : t("gitDirty")}${repository.branch ? ` · ${repository.branch}` : ""}` }}
            <div v-for="path in repository.affected" :key="path.path" class="mweb-detail-meta">
              {{ `${path.status || t("gitUnchanged")} ${path.path}` }}
            </div>
          </li>
        </ul>
        <div v-if="activePage" class="mweb-plugin-page-host">
          <header class="mweb-plugin-page-header">
            <strong>{{ activePage.name }}</strong>
            <button
              type="button"
              class="mweb-ghost"
              @click="closePluginPage('plugin_page_closed')"
            >{{ t("closePluginPage") }}</button>
          </header>
          <iframe
            ref="activePageFrame"
            class="mweb-plugin-page-frame"
            :title="activePage.name"
            :src="activePage.url"
            sandbox="allow-scripts"
            referrerpolicy="no-referrer"
          />
        </div>
      </section>
      <section
        v-for="entry in checkpoint.files"
        :key="entry.path"
        class="mweb-management-group"
      >
        <h3>{{ entry.path }}</h3>
        <p class="mweb-detail-meta">{{ `${entry.beforeRevision} → ${entry.afterRevision}` }}</p>
        <pre v-if="entry.diff">{{ entry.diff }}</pre>
        <p v-if="entry.diffTruncated" class="mweb-muted">{{ t("diffPreviewTruncated") }}</p>
      </section>
      <button
        v-if="checkpoint.checkpoint.complete && !checkpoint.checkpoint.restored"
        type="button"
        class="mweb-stop"
        :disabled="busy"
        @click="restoreCheckpoint(checkpoint)"
      >{{ t("restoreCheckpoint") }}</button>
      <button
        v-if="onFork && checkpoint.checkpoint.complete && !checkpoint.checkpoint.restored"
        type="button"
        class="mweb-stop"
        :disabled="busy"
        @click="restoreCheckpoint(checkpoint, true)"
      >{{ t("restoreCheckpointAndFork") }}</button>
    </section>

    <section v-if="file" class="mweb-management-review" :aria-label="t('fileChangeReview')">
      <h3>{{ file.file.path }}</h3>
      <p class="mweb-detail-meta">{{ t("runLabel", file.file.runId) }}</p>
      <p
        class="mweb-detail-meta">{{ `${file.file.beforeRevision} → ${file.file.afterRevision}` }}</p>
      <pre v-if="file.diff">{{ file.diff }}</pre>
      <p v-if="file.diffTruncated" class="mweb-muted">{{ t("diffPreviewTruncated") }}</p>
      <button
        v-if="file.file.canRevert"
        type="button"
        class="mweb-stop"
        :disabled="busy"
        @click="revertFile(file)"
      >{{ t("revertChange") }}</button>
    </section>
  </section>
</template>

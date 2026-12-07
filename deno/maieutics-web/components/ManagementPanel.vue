<script setup lang="ts">
import { onScopeDispose, ref, shallowRef, watch } from "vue";
import { UiIcon } from "../../maieutics-ui/mod.ts";
import {
  type DeclarationItem,
  type FileChange,
  type FileReview,
  managementClient,
  type ManagementRequest,
  type ManagementSnapshot,
  type PluginDeclaration,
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
  localize?: Localizer;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const owner = new AbortController();
onScopeDispose(() => owner.abort());
const client = () => managementClient(props.request, props.sessionId, owner.signal);

const snapshot = shallowRef<ManagementSnapshot>();
const plugin = shallowRef<PluginDeclaration>();
const files = shallowRef<FileChange[]>();
const file = shallowRef<FileReview>();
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
  return run(async (activeClient) => {
    if (props.mode === "status") {
      snapshot.value = await activeClient.status();
      plugin.value = undefined;
    } else {
      files.value = await activeClient.changes(props.runId);
      file.value = undefined;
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

const openPlugin = (id: string) => {
  void run(async (activeClient) => {
    plugin.value = undefined;
    plugin.value = await activeClient.declaration(id);
  });
};

const approvePlugin = (selected: PluginDeclaration) => {
  if (!confirm(t("confirmApproveDeclaration", selected.name))) return;
  void run(async (activeClient) => {
    plugin.value = await activeClient.approve(selected);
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
            {{ `${project.name} · ${project.state} · ${project.path}` }}
          </li>
        </ul>
        <p v-else class="mweb-muted">{{ t("none") }}</p>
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
      </section>

      <section class="mweb-management-group">
        <h3>{{ t("workspaceToolPermissions") }}</h3>
        <ul v-if="snapshot.permissions.length">
          <li v-for="(rule, index) in snapshot.permissions" :key="`${rule.kind}-${index}`">
            {{
              t(
                "permissionRuleSummary",
                rule.kind,
                rule.allowAll ? t("all") : rule.allows,
                rule.denyAll ? t("all") : rule.denies,
              )
            }}
          </li>
        </ul>
        <p v-else class="mweb-muted">{{ t("none") }}</p>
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
          </li>
        </ul>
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

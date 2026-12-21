<script setup lang="ts">
import { computed, onScopeDispose, reactive, ref, shallowRef, watch } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import type {
  ChatGptAccountsResponse,
  ChatGptLoginStart,
  DiscoveredModelEntry,
  EndpointProbe,
  ProviderConfigSnapshot,
  ProviderProfile,
  ProviderProfileUpsertRequest,
  ProviderSource,
  ProviderSourceUpsertRequest,
} from "../../maieutics-frontend/frontendProtocol.ts";
import type { ApiManagementHost } from "./providerContracts.ts";
import ApiProviderListSection from "./ApiProviderListSection.vue";
import ChatGptSubscriptionSection from "./ChatGptSubscriptionSection.vue";
import ProviderModelPickerDialog, {
  type ModelPickerChangeSet,
} from "./ProviderModelPickerDialog.vue";
import UiButton from "./UiButton.vue";
import UiIcon from "./UiIcon.vue";

type TabId = "chatgpt" | "providers" | "profiles";

const props = defineProps<{
  host: ApiManagementHost;
  localize?: ConversationLocalizer;
  initialTab?: TabId;
  layout?: "tabs" | "stacked";
}>();

const t: ConversationLocalizer = (message, ...args) =>
  (props.localize ?? formatConversationMessage)(message, ...args);

const owner = new AbortController();
let pollTimer: ReturnType<typeof setTimeout> | undefined;
onScopeDispose(() => {
  if (pollTimer !== undefined) clearTimeout(pollTimer);
  owner.abort();
});

const loading = ref(false);
const busy = ref(false);
const notice = ref("");
const error = ref("");
const config = shallowRef<ProviderConfigSnapshot>();
const chatGpt = shallowRef<ChatGptAccountsResponse>();

const activeFlow = shallowRef<ChatGptLoginStart | null>(null);
const discoveredModelsBySource = reactive<Record<string, readonly DiscoveredModelEntry[]>>({});
const discoveryFailureBySource = reactive<Record<string, string | null>>({});
const probeResultsBySource = reactive<Record<string, EndpointProbe>>({});
const discoveringSource = ref<string | null>(null);
const probingSource = ref<string | null>(null);

const picker = reactive<{
  open: boolean;
  mode: "pick" | "edit";
  sourceId: string;
  editingProfile: ProviderProfile | null;
}>({
  open: false,
  mode: "pick",
  sourceId: "",
  editingProfile: null,
});

const chatGptAccounts = computed(() => chatGpt.value?.accounts ?? []);
const allSources = computed(() => config.value?.sources ?? []);
const allSourceIds = computed(() => allSources.value.map((source) => source.id));
const apiSources = computed(() => allSources.value.filter((source) => source.origin !== "chatgpt"));
const allProfiles = computed(() => config.value?.profiles ?? []);
const allProfileIds = computed(() => allProfiles.value.map((profile) => profile.id));
const storageBackend = computed(
  () => config.value?.storageBackend || chatGpt.value?.storageBackend || "",
);
const isWritable = computed(() => config.value?.writable ?? false);

const profilesBySource = computed<Record<string, readonly ProviderProfile[]>>(() => {
  const grouped: Record<string, ProviderProfile[]> = {};
  for (const profile of allProfiles.value) {
    const key = profile.sourceId.toLowerCase();
    const list = grouped[key] ?? (grouped[key] = []);
    list.push(profile);
  }
  return grouped;
});

const pickerSource = computed<ProviderSource | null>(() => {
  const key = picker.sourceId.toLowerCase();
  return allSources.value.find((source) => source.id.toLowerCase() === key) ?? null;
});

const pickerProfiles = computed<readonly ProviderProfile[]>(() =>
  profilesBySource.value[picker.sourceId.toLowerCase()] ?? []
);

const pickerDiscoveredModels = computed<readonly DiscoveredModelEntry[]>(() => {
  const key = picker.sourceId.toLowerCase();
  const live = discoveredModelsBySource[key];
  if (live?.length) return live;
  const cached = pickerSource.value?.cachedModels ?? [];
  return cached.map((id) => ({ id }));
});

const pickerDiscoveryFailure = computed<string | null>(
  () => discoveryFailureBySource[picker.sourceId.toLowerCase()] ?? null,
);

const backendLabel = (backend: string) => {
  switch (backend) {
    case "macos-keychain":
      return t(messages.apiBackendMacOsKeychain);
    case "windows-dpapi":
      return t(messages.apiBackendWindowsDpapi);
    case "linux-secret-service":
      return t(messages.apiBackendLinuxSecretService);
    case "restricted-file":
      return t(messages.apiBackendRestrictedFile);
    default:
      return backend || "—";
  }
};

const errorText = (err: unknown): string => {
  if (err instanceof Error && err.message) return err.message;
  return String(err);
};

const askConfirm = async (message: string, confirmLabel?: string): Promise<boolean> => {
  if (props.host.confirm) return await props.host.confirm(message, confirmLabel);
  if (typeof globalThis.confirm === "function") return globalThis.confirm(message);
  return true;
};

const copyText = async (value: string, successMessage: string) => {
  if (!value) return;
  try {
    if (props.host.copyText) {
      await props.host.copyText(value);
    } else if (navigator.clipboard) {
      await navigator.clipboard.writeText(value);
    }
    notice.value = successMessage;
  } catch {
    // Clipboard access may be blocked in restricted contexts.
  }
};

const loadAll = async () => {
  loading.value = true;
  error.value = "";
  try {
    const [cfgResult, cgResult] = await Promise.allSettled([
      props.host.loadConfig(owner.signal),
      props.host.loadChatGpt(owner.signal),
    ]);
    if (owner.signal.aborted) return;
    if (cfgResult.status === "fulfilled") {
      config.value = cfgResult.value;
      for (const source of cfgResult.value?.sources ?? []) {
        const key = source.id.toLowerCase();
        if (source.cachedModels?.length && !discoveredModelsBySource[key]?.length) {
          discoveredModelsBySource[key] = source.cachedModels.map((id) => ({ id }));
        }
      }
    } else {
      error.value = errorText(cfgResult.reason);
    }
    if (cgResult.status === "fulfilled") {
      chatGpt.value = cgResult.value;
    } else if (!error.value) {
      error.value = errorText(cgResult.reason);
    }
  } finally {
    if (!owner.signal.aborted) loading.value = false;
  }
};

watch(
  () => props.host,
  () => void loadAll(),
  { immediate: true },
);

// --- ChatGPT Subscription Flow ---

const clearPoll = () => {
  if (pollTimer !== undefined) {
    clearTimeout(pollTimer);
    pollTimer = undefined;
  }
};

const sourceIdForChatGptAccount = (account: string): string =>
  account.toLowerCase() === "default" ? "chatgpt" : `chatgpt-${account.toLowerCase()}`;

const finishChatGptFlow = async (label: string, account: string) => {
  clearPoll();
  activeFlow.value = null;
  notice.value = t(messages.apiSignedInSuccess, label);
  await loadAll();
  const sid = sourceIdForChatGptAccount(account);
  await fetchModelsForSource(sid, false);
  await loadAll();
  props.host.onChanged?.();
};

const schedulePoll = (flowId: string) => {
  clearPoll();
  pollTimer = setTimeout(async () => {
    if (owner.signal.aborted || activeFlow.value?.flowId !== flowId) return;
    try {
      const status = await props.host.pollChatGptLogin(flowId, owner.signal);
      if (owner.signal.aborted || activeFlow.value?.flowId !== flowId) return;
      if (status.status === "pending") {
        schedulePoll(flowId);
        return;
      }
      if (status.status === "completed") {
        const label = status.accountSummary?.email || status.account;
        await finishChatGptFlow(label, status.account);
        return;
      }
      activeFlow.value = null;
      if (status.status !== "cancelled") {
        error.value = status.errorDetail || status.errorCode || t(messages.apiSignInFailed);
      }
    } catch (err) {
      if (!owner.signal.aborted && activeFlow.value?.flowId === flowId) {
        activeFlow.value = null;
        error.value = errorText(err);
      }
    }
  }, 1200);
};

const startChatGptLogin = async (mode: "pkce" | "device", account?: string) => {
  if (busy.value) return;
  busy.value = true;
  error.value = "";
  notice.value = "";
  clearPoll();
  try {
    const targetAccount = account?.trim() || undefined;
    const started = await props.host.startChatGptLogin(mode, targetAccount, owner.signal);
    if (owner.signal.aborted) return;
    activeFlow.value = started;

    if (started.mode === "pkce" && started.authorizeUrl) {
      await props.host.openExternal(started.authorizeUrl);
    } else if (started.mode === "device") {
      if (started.userCode) await copyText(started.userCode, t(messages.apiCopiedCode));
      if (started.verificationUrl) await props.host.openExternal(started.verificationUrl);
    }
    schedulePoll(started.flowId);
  } catch (err) {
    if (!owner.signal.aborted) error.value = errorText(err);
  } finally {
    if (!owner.signal.aborted) busy.value = false;
  }
};

const submitManualCallback = async (callbackUrl: string) => {
  const flow = activeFlow.value;
  if (!flow || !callbackUrl || busy.value) return;
  busy.value = true;
  error.value = "";
  try {
    const status = await props.host.submitChatGptCallback(flow.flowId, callbackUrl, owner.signal);
    if (owner.signal.aborted) return;
    if (status.status === "completed") {
      const label = status.accountSummary?.email || status.account;
      await finishChatGptFlow(label, status.account);
    } else if (status.status !== "pending") {
      activeFlow.value = null;
      error.value = status.errorDetail || status.errorCode || t(messages.apiSignInFailed);
    }
  } catch (err) {
    if (!owner.signal.aborted) error.value = errorText(err);
  } finally {
    if (!owner.signal.aborted) busy.value = false;
  }
};

const cancelChatGptLogin = async () => {
  const flow = activeFlow.value;
  if (!flow) return;
  clearPoll();
  activeFlow.value = null;
  try {
    await props.host.cancelChatGptLogin(flow.flowId, owner.signal);
  } catch {
    // Ignore cancellation failures for already-settled flows.
  }
};

const logoutChatGpt = async (account: string) => {
  if (busy.value) return;
  const ok = await askConfirm(t(messages.apiConfirmSignOut, account), t(messages.apiSignOut));
  if (!ok || owner.signal.aborted) return;
  busy.value = true;
  error.value = "";
  notice.value = "";
  try {
    await props.host.logoutChatGpt(account, owner.signal);
    if (owner.signal.aborted) return;
    notice.value = t(messages.apiSignedOutSuccess, account);
    await loadAll();
    props.host.onChanged?.();
  } catch (err) {
    if (!owner.signal.aborted) error.value = errorText(err);
  } finally {
    if (!owner.signal.aborted) busy.value = false;
  }
};

const saveSource = async (
  sourceId: string,
  request: ProviderSourceUpsertRequest,
  isNew: boolean,
): Promise<boolean> => {
  if (busy.value) return false;
  busy.value = true;
  error.value = "";
  notice.value = "";
  try {
    config.value = await props.host.upsertSource(sourceId, request, owner.signal);
    if (owner.signal.aborted) return false;
    notice.value = t(messages.apiSourceSaved, sourceId);
    props.host.onChanged?.();
    if (isNew && isWritable.value) {
      openModelPicker(sourceId);
    }
    return true;
  } catch (err) {
    if (!owner.signal.aborted) error.value = errorText(err);
    return false;
  } finally {
    if (!owner.signal.aborted) busy.value = false;
  }
};

const deleteSource = async (source: ProviderSource) => {
  if (busy.value) return;
  const dependentCount = allProfiles.value.filter(
    (p) => p.editable && p.sourceId.toLowerCase() === source.id.toLowerCase(),
  ).length;
  const message = dependentCount > 0
    ? t(messages.apiConfirmDeleteSourceWithProfiles, source.id, dependentCount)
    : t(messages.apiConfirmDeleteSource, source.id);
  const ok = await askConfirm(message, t(messages.apiDelete));
  if (!ok || owner.signal.aborted) return;

  busy.value = true;
  error.value = "";
  notice.value = "";
  try {
    config.value = await props.host.deleteSource(source.id, dependentCount > 0, owner.signal);
    if (owner.signal.aborted) return;
    const key = source.id.toLowerCase();
    delete discoveredModelsBySource[key];
    delete discoveryFailureBySource[key];
    delete probeResultsBySource[source.id];
    notice.value = t(messages.apiSourceDeleted, source.id);
    props.host.onChanged?.();
  } catch (err) {
    if (!owner.signal.aborted) error.value = errorText(err);
  } finally {
    if (!owner.signal.aborted) busy.value = false;
  }
};

const fetchModelsForSource = async (sourceId: string, surfaceNotice: boolean) => {
  if (discoveringSource.value === sourceId) return;
  discoveringSource.value = sourceId;
  const key = sourceId.toLowerCase();
  discoveryFailureBySource[key] = null;
  try {
    const groups = await props.host.discoverModels(sourceId, owner.signal);
    if (owner.signal.aborted) return;
    const failure = groups.find((g) => g.failure)?.failure ?? null;
    const models = groups.flatMap((g) => g.models);
    discoveredModelsBySource[key] = models;
    discoveryFailureBySource[key] = failure && models.length === 0 ? failure : null;
    if (surfaceNotice) {
      if (failure && models.length === 0) {
        error.value = `${sourceId}: ${failure}`;
      } else {
        notice.value = t(messages.apiDiscoveredCount, models.length);
      }
    }
    props.host.onChanged?.();
  } catch (err) {
    if (!owner.signal.aborted) {
      const msg = errorText(err);
      discoveryFailureBySource[key] = msg;
      if (surfaceNotice) error.value = msg;
    }
  } finally {
    if (!owner.signal.aborted && discoveringSource.value === sourceId) {
      discoveringSource.value = null;
    }
  }
};

const openModelPicker = (sourceId: string) => {
  error.value = "";
  picker.mode = "pick";
  picker.sourceId = sourceId;
  picker.editingProfile = null;
  picker.open = true;
  const source = allSources.value.find((item) => item.id.toLowerCase() === sourceId.toLowerCase());
  if (source?.supportsDiscovery !== false) {
    void fetchModelsForSource(sourceId, false);
  }
};

const openEditProfile = (profile: ProviderProfile) => {
  error.value = "";
  picker.mode = "edit";
  picker.sourceId = profile.sourceId;
  picker.editingProfile = profile;
  picker.open = true;
};

const closePicker = () => {
  picker.open = false;
  picker.editingProfile = null;
};

const probeSource = async (sourceId: string) => {
  if (probingSource.value) return;
  probingSource.value = sourceId;
  error.value = "";
  notice.value = "";
  try {
    const key = sourceId.toLowerCase();
    const probeModel = profilesBySource.value[key]?.[0]?.model ??
      discoveredModelsBySource[key]?.[0]?.id;
    const probe = await props.host.probeEndpoint(sourceId, probeModel, owner.signal);
    if (owner.signal.aborted) return;
    probeResultsBySource[sourceId] = probe;
  } catch (err) {
    if (!owner.signal.aborted) error.value = errorText(err);
  } finally {
    if (!owner.signal.aborted) probingSource.value = null;
  }
};

const applyPickerSelection = async (changes: ModelPickerChangeSet): Promise<boolean> => {
  if (busy.value) return false;
  busy.value = true;
  error.value = "";
  notice.value = "";
  try {
    config.value = await props.host.batchUpdateProfiles(changes, owner.signal);
    if (owner.signal.aborted) return false;
    notice.value = t(
      messages.apiModelsApplied,
      changes.upserts.length,
      changes.deletes.length,
    );
    props.host.onChanged?.();
    return true;
  } catch (err) {
    if (!owner.signal.aborted) error.value = errorText(err);
    return false;
  } finally {
    if (!owner.signal.aborted) busy.value = false;
  }
};

const saveProfile = async (
  profileId: string,
  request: ProviderProfileUpsertRequest,
  expectedConfigFingerprint?: string,
): Promise<boolean> => {
  if (busy.value) return false;
  busy.value = true;
  error.value = "";
  notice.value = "";
  const fingerprint = expectedConfigFingerprint ?? config.value?.configFingerprint;
  try {
    config.value = await props.host.batchUpdateProfiles(
      {
        upserts: [{ profileId, request, createOnly: false }],
        deletes: [],
        expectedSourceId: request.sourceId,
        ...(fingerprint ? { expectedConfigFingerprint: fingerprint } : {}),
      },
      owner.signal,
    );
    if (owner.signal.aborted) return false;
    notice.value = t(messages.apiProfileSaved, profileId);
    props.host.onChanged?.();
    return true;
  } catch (err) {
    if (!owner.signal.aborted) error.value = errorText(err);
    return false;
  } finally {
    if (!owner.signal.aborted) busy.value = false;
  }
};

const deleteProfile = async (profile: ProviderProfile) => {
  if (busy.value) return;
  const fingerprint = config.value?.configFingerprint;
  const ok = await askConfirm(
    t(messages.apiConfirmDeleteProfile, profile.id),
    t(messages.apiDelete),
  );
  if (!ok || owner.signal.aborted) return;
  busy.value = true;
  error.value = "";
  notice.value = "";
  try {
    config.value = await props.host.batchUpdateProfiles(
      {
        upserts: [],
        deletes: [profile.id],
        expectedSourceId: profile.sourceId,
        ...(fingerprint ? { expectedConfigFingerprint: fingerprint } : {}),
      },
      owner.signal,
    );
    if (owner.signal.aborted) return;
    notice.value = t(messages.apiProfileDeleted, profile.id);
    props.host.onChanged?.();
  } catch (err) {
    if (!owner.signal.aborted) error.value = errorText(err);
  } finally {
    if (!owner.signal.aborted) busy.value = false;
  }
};

const setDefaultProfile = async (profileId: string) => {
  if (busy.value) return;
  busy.value = true;
  error.value = "";
  notice.value = "";
  try {
    config.value = await props.host.setDefaultProfile(profileId, owner.signal);
    if (owner.signal.aborted) return;
    notice.value = t(messages.apiDefaultUpdated, profileId);
    props.host.onChanged?.();
  } catch (err) {
    if (!owner.signal.aborted) error.value = errorText(err);
  } finally {
    if (!owner.signal.aborted) busy.value = false;
  }
};
</script>

<template>
  <section
    class="mui-api"
    data-layout="stacked"
    :aria-label="t(messages.apiTitle)"
  >
    <header class="mui-api-header">
      <div class="mui-api-heading">
        <h2>{{ t(messages.apiTitle) }}</h2>
        <p class="mui-api-muted">{{ t(messages.apiSubtitle) }}</p>
      </div>
      <div class="mui-api-actions">
        <span v-if="storageBackend" class="mui-api-tag">
          {{ t(messages.apiSecretStorage, backendLabel(storageBackend)) }}
        </span>
        <UiButton
          variant="ghost"
          icon="refresh"
          :icon-size="13"
          :disabled="loading || busy"
          @click="void loadAll()"
        >{{ t(messages.apiRefresh) }}</UiButton>
      </div>
    </header>

    <p v-if="config?.configPath" class="mui-api-meta">
      {{ t(messages.apiConfigFile, config.configPath) }}
    </p>
    <p v-if="config?.usesLegacySchema" role="alert" class="mui-api-notice mui-api-notice-warn">
      <UiIcon name="alert" :size="14" />
      <span>{{ t(messages.apiLegacySchemaNotice) }}</span>
    </p>
    <p v-else-if="config && !config.writable" role="status"
      class="mui-api-notice mui-api-notice-warn">
      <UiIcon name="alert" :size="14" />
      <span>{{ t(messages.apiReadOnlyNotice) }}</span>
    </p>
    <p v-if="notice" role="status" class="mui-api-notice mui-api-notice-ok">
      <UiIcon name="check" :size="14" />
      <span>{{ notice }}</span>
    </p>
    <p v-if="error" role="alert" class="mui-api-notice mui-api-notice-error">
      <UiIcon name="alert" :size="14" />
      <span>{{ error }}</span>
    </p>

    <p v-if="loading && !config && !chatGpt" role="status" class="mui-api-muted">
      {{ t(messages.loading) }}
    </p>

    <ChatGptSubscriptionSection
      :accounts="chatGptAccounts"
      :active-flow="activeFlow"
      :profiles-by-source="profilesBySource"
      :writable="isWritable"
      :busy="busy"
      :discovering-source="discoveringSource"
      :localize="localize"
      :on-start-login="(mode, account) => void startChatGptLogin(mode, account)"
      :on-submit-callback="(url) => void submitManualCallback(url)"
      :on-cancel-login="() => void cancelChatGptLogin()"
      :on-logout="(account) => void logoutChatGpt(account)"
      :on-select-models="openModelPicker"
      :on-set-default="(profileId) => void setDefaultProfile(profileId)"
      :on-edit-profile="openEditProfile"
      :on-delete-profile="(profile) => void deleteProfile(profile)"
      :on-open-external="(url) => void host.openExternal(url)"
      :on-copy-link="(url) => void copyText(url, t(messages.apiCopiedLink))"
      :on-copy-code="(code) => void copyText(code, t(messages.apiCopiedCode))"
    />

    <ApiProviderListSection
      :sources="apiSources"
      :all-source-ids="allSourceIds"
      :profiles-by-source="profilesBySource"
      :probes-by-source="probeResultsBySource"
      :writable="isWritable"
      :busy="busy"
      :discovering-source="discoveringSource"
      :probing-source="probingSource"
      :localize="localize"
      :on-save-source="saveSource"
      :on-delete-source="(source) => void deleteSource(source)"
      :on-select-models="openModelPicker"
      :on-probe-source="(sourceId) => void probeSource(sourceId)"
      :on-set-default="(profileId) => void setDefaultProfile(profileId)"
      :on-edit-profile="openEditProfile"
      :on-delete-profile="(profile) => void deleteProfile(profile)"
    />

    <ProviderModelPickerDialog
      :open="picker.open"
      :mode="picker.mode"
      :source="pickerSource"
      :source-id="picker.sourceId"
      :profiles-for-source="pickerProfiles"
      :all-profile-ids="allProfileIds"
      :discovered-models="pickerDiscoveredModels"
      :discovery-failure="pickerDiscoveryFailure"
      :discovering="discoveringSource !== null && discoveringSource.toLowerCase() === picker.sourceId.toLowerCase()"
      :editing-profile="picker.editingProfile"
      :writable="isWritable"
      :busy="busy"
      :config-fingerprint="config?.configFingerprint"
      :submit-error="error"
      :localize="localize"
      :on-refresh-models="(sourceId) => void fetchModelsForSource(sourceId, false)"
      :on-apply-selection="applyPickerSelection"
      :on-save-single-profile="saveProfile"
      :on-close="closePicker"
    />
  </section>
</template>

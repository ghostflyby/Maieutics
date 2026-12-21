<script setup lang="ts">
import { computed, reactive, ref, watch } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import {
  type DiscoveredModelEntry,
  type ProviderProfile,
  type ProviderProfileBatchRequest,
  type ProviderProfileUpsertRequest,
  type ProviderSource,
  validateModelPickerBatch,
} from "../../maieutics-frontend/frontendProtocol.ts";
import UiButton from "./UiButton.vue";
import UiIcon from "./UiIcon.vue";

export type ModelPickerChangeSet = ProviderProfileBatchRequest;

interface PickerRowDraft {
  readonly key: string;
  readonly model: string;
  readonly existingProfileId: string | null;
  readonly existingProfile: ProviderProfile | null;
  readonly discoveredContextWindow: number | null;
  readonly discoveredMaxOutputTokens: number | null;
  selected: boolean;
  expanded: boolean;
  customized: boolean;
  profileId: string;
  reasoningEffort: string;
  maxOutputTokens: string;
  contextWindow: string;
  enableWebFetch: boolean;
  enableCodeInterpreter: boolean;
  fileSearchVectorStoreId: string;
  setAsDefault: boolean;
}

const props = defineProps<{
  open: boolean;
  mode: "pick" | "edit";
  source: ProviderSource | null;
  sourceId: string;
  profilesForSource: readonly ProviderProfile[];
  allProfileIds: readonly string[];
  discoveredModels: readonly DiscoveredModelEntry[];
  discoveryFailure: string | null;
  discovering: boolean;
  editingProfile: ProviderProfile | null;
  writable: boolean;
  busy: boolean;
  configFingerprint?: string;
  submitError?: string;
  localize?: ConversationLocalizer;
  onRefreshModels: (sourceId: string) => void;
  onApplySelection: (changes: ModelPickerChangeSet) => Promise<boolean>;
  onSaveSingleProfile: (
    profileId: string,
    request: ProviderProfileUpsertRequest,
    expectedConfigFingerprint?: string,
  ) => Promise<boolean>;
  onClose: () => void;
}>();

const t: ConversationLocalizer = (message, ...args) =>
  (props.localize ?? formatConversationMessage)(message, ...args);

const dialogRef = ref<HTMLDialogElement | null>(null);
const filterQuery = ref("");
const customModelInput = ref("");
const rows = ref<PickerRowDraft[]>([]);
const openedConfigFingerprint = ref<string | undefined>(undefined);

const singleForm = reactive({
  id: "",
  model: "",
  maxOutputTokens: "",
  reasoningEffort: "",
  contextWindow: "",
  enableWebFetch: false,
  enableCodeInterpreter: false,
  fileSearchVectorStoreId: "",
  setAsDefault: false,
});

const sanitizeId = (raw: string): string => {
  const cleaned = raw
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9._-]+/g, "-")
    .replace(/^[^a-z0-9]+/, "")
    .slice(0, 64);
  return cleaned || "model";
};

const allocateProfileId = (model: string, reserved: Set<string>): string => {
  const base = sanitizeId(model);
  if (!reserved.has(base)) {
    reserved.add(base);
    return base;
  }
  const sourcePrefixed = sanitizeId(`${props.sourceId}-${model}`);
  if (!reserved.has(sourcePrefixed)) {
    reserved.add(sourcePrefixed);
    return sourcePrefixed;
  }
  for (let i = 2;; i++) {
    const suffix = `-${i}`;
    const candidate = `${base.slice(0, Math.max(1, 64 - suffix.length))}${suffix}`;
    if (!reserved.has(candidate)) {
      reserved.add(candidate);
      return candidate;
    }
  }
};

const parseOptionalInt = (raw: string): number | null => {
  const trimmed = raw.trim();
  if (!trimmed) return null;
  const parsed = Number.parseInt(trimmed, 10);
  return Number.isFinite(parsed) && parsed > 0 ? parsed : null;
};

const buildDraftRows = (preserveCurrentEdits: boolean) => {
  const existingByKey = new Map<string, PickerRowDraft>();
  if (preserveCurrentEdits) {
    for (const row of rows.value) existingByKey.set(row.key, row);
  }

  const reserved = new Set(props.allProfileIds.map((id) => id.toLowerCase()));
  const next: PickerRowDraft[] = [];
  const seenModels = new Set<string>();

  const discoveredMap = new Map<string, DiscoveredModelEntry>();
  for (const item of props.discoveredModels) {
    const lower = item.id.toLowerCase();
    if (!discoveredMap.has(lower)) discoveredMap.set(lower, item);
  }

  // 1. Existing editable profiles for this source first (pre-checked).
  for (const profile of props.profilesForSource) {
    if (!profile.editable) continue;
    const key = `profile:${profile.id.toLowerCase()}`;
    seenModels.add(profile.model.toLowerCase());
    const prev = existingByKey.get(key);
    const meta = discoveredMap.get(profile.model.toLowerCase());
    if (prev) {
      next.push(prev);
      continue;
    }
    next.push({
      key,
      model: profile.model,
      existingProfileId: profile.id,
      existingProfile: profile,
      discoveredContextWindow: meta?.contextWindow ?? null,
      discoveredMaxOutputTokens: meta?.maxOutputTokens ?? null,
      selected: true,
      expanded: false,
      customized: false,
      profileId: profile.id,
      reasoningEffort: profile.reasoningEffort ?? "",
      maxOutputTokens: profile.maxOutputTokens ? String(profile.maxOutputTokens) : "",
      contextWindow: profile.contextWindow ? String(profile.contextWindow) : "",
      enableWebFetch: profile.enableWebFetch,
      enableCodeInterpreter: profile.enableCodeInterpreter,
      fileSearchVectorStoreId: profile.fileSearchVectorStoreId ?? "",
      setAsDefault: profile.isDefault,
    });
  }

  // 2. Discovered models not yet bound to an editable profile.
  for (const entry of props.discoveredModels) {
    const lower = entry.id.toLowerCase();
    if (seenModels.has(lower)) continue;
    seenModels.add(lower);
    const key = `model:${lower}`;
    const prev = existingByKey.get(key);
    if (prev) {
      next.push(prev);
      continue;
    }
    next.push({
      key,
      model: entry.id,
      existingProfileId: null,
      existingProfile: null,
      discoveredContextWindow: entry.contextWindow ?? null,
      discoveredMaxOutputTokens: entry.maxOutputTokens ?? null,
      selected: false,
      expanded: false,
      customized: false,
      profileId: allocateProfileId(entry.id, reserved),
      reasoningEffort: "",
      maxOutputTokens: "",
      contextWindow: "",
      enableWebFetch: false,
      enableCodeInterpreter: false,
      fileSearchVectorStoreId: "",
      setAsDefault: false,
    });
  }

  // 3. Preserve manually added custom models while dialog stays open.
  if (preserveCurrentEdits) {
    for (const prev of rows.value) {
      if (prev.key.startsWith("custom:") && !seenModels.has(prev.model.toLowerCase())) {
        seenModels.add(prev.model.toLowerCase());
        next.push(prev);
      }
    }
  }

  rows.value = next;
};

const populateSingleForm = (profile: ProviderProfile) => {
  singleForm.id = profile.id;
  singleForm.model = profile.model;
  singleForm.maxOutputTokens = profile.maxOutputTokens ? String(profile.maxOutputTokens) : "";
  singleForm.reasoningEffort = profile.reasoningEffort ?? "";
  singleForm.contextWindow = profile.contextWindow ? String(profile.contextWindow) : "";
  singleForm.enableWebFetch = profile.enableWebFetch;
  singleForm.enableCodeInterpreter = profile.enableCodeInterpreter;
  singleForm.fileSearchVectorStoreId = profile.fileSearchVectorStoreId ?? "";
  singleForm.setAsDefault = profile.isDefault;
};

watch(
  () => [props.open, props.mode, props.sourceId, props.editingProfile?.id] as const,
  ([open, mode]) => {
    const el = dialogRef.value;
    if (open) {
      filterQuery.value = "";
      customModelInput.value = "";
      openedConfigFingerprint.value = props.configFingerprint;
      if (mode === "edit" && props.editingProfile) {
        populateSingleForm(props.editingProfile);
      } else {
        buildDraftRows(false);
      }
      if (el && !el.open) el.showModal();
    } else if (el?.open) {
      el.close();
    }
  },
  { flush: "post" },
);

watch(
  () => props.discoveredModels,
  () => {
    if (props.open && props.mode === "pick") buildDraftRows(true);
  },
);

const filteredRows = computed(() => {
  const q = filterQuery.value.trim().toLowerCase();
  if (!q) return rows.value;
  return rows.value.filter(
    (row) =>
      row.model.toLowerCase().includes(q) ||
      row.profileId.toLowerCase().includes(q),
  );
});

const selectedCount = computed(() => rows.value.filter((row) => row.selected).length);

const validationResult = computed(() => validateModelPickerBatch(props.allProfileIds, rows.value));

const validationError = computed(() => {
  const result = validationResult.value;
  if (result.ok) return "";
  if (result.kind === "empty_id") return t(messages.apiProfileIdRequired, result.model);
  if (result.kind === "existing_conflict") {
    return t(messages.apiProfileIdExists, result.profileId);
  }
  return t(messages.apiProfileIdDuplicate, result.profileId);
});

const addCustomModel = () => {
  const model = customModelInput.value.trim();
  if (!model) return;
  const lower = model.toLowerCase();
  const existing = rows.value.find((row) => row.model.toLowerCase() === lower);
  if (existing) {
    existing.selected = true;
    existing.expanded = true;
    customModelInput.value = "";
    return;
  }
  const reserved = new Set([
    ...props.allProfileIds.map((id) => id.toLowerCase()),
    ...rows.value.map((row) => row.profileId.toLowerCase()),
  ]);
  rows.value.unshift({
    key: `custom:${lower}`,
    model,
    existingProfileId: null,
    existingProfile: null,
    discoveredContextWindow: null,
    discoveredMaxOutputTokens: null,
    selected: true,
    expanded: false,
    customized: true,
    profileId: allocateProfileId(model, reserved),
    reasoningEffort: "",
    maxOutputTokens: "",
    contextWindow: "",
    enableWebFetch: false,
    enableCodeInterpreter: false,
    fileSearchVectorStoreId: "",
    setAsDefault: false,
  });
  customModelInput.value = "";
};

const defaultRadioGroupName = computed(() => `mui-picker-default-${props.sourceId}`);

const selectDefaultRow = (target: PickerRowDraft) => {
  for (const row of rows.value) row.setAsDefault = row === target;
  target.selected = true;
  target.customized = true;
};

const handleRowSelectedChange = (target: PickerRowDraft) => {
  if (!target.selected) {
    target.setAsDefault = false;
  }
};

const isRowModified = (row: PickerRowDraft): boolean => {
  const existing = row.existingProfile;
  if (!existing) return true;
  if (row.customized) return true;
  return (
    (row.reasoningEffort || null) !== (existing.reasoningEffort ?? null) ||
    parseOptionalInt(row.maxOutputTokens) !== (existing.maxOutputTokens ?? null) ||
    parseOptionalInt(row.contextWindow) !== (existing.contextWindow ?? null) ||
    row.enableWebFetch !== existing.enableWebFetch ||
    row.enableCodeInterpreter !== existing.enableCodeInterpreter ||
    (row.fileSearchVectorStoreId.trim() || null) !== (existing.fileSearchVectorStoreId ?? null) ||
    row.setAsDefault !== existing.isDefault
  );
};

const submitPick = async () => {
  if (props.busy) return;
  if (!validationResult.value.ok) return;
  const upserts: {
    profileId: string;
    request: ProviderProfileUpsertRequest;
    createOnly: boolean;
  }[] = [];
  const deletes: string[] = [];

  for (const row of rows.value) {
    if (row.selected) {
      if (!row.existingProfileId || isRowModified(row)) {
        const profileId = (row.existingProfileId ?? row.profileId).trim();
        if (!profileId) return;
        upserts.push({
          profileId,
          createOnly: row.existingProfileId === null,
          request: {
            sourceId: props.sourceId,
            model: row.model,
            maxOutputTokens: parseOptionalInt(row.maxOutputTokens),
            reasoningEffort: row.reasoningEffort || null,
            contextWindow: parseOptionalInt(row.contextWindow),
            enableWebFetch: row.enableWebFetch,
            enableCodeInterpreter: row.enableCodeInterpreter,
            fileSearchVectorStoreId: row.fileSearchVectorStoreId.trim() || null,
            setAsDefault: row.setAsDefault,
          },
        });
      }
    } else if (row.existingProfileId) {
      deletes.push(row.existingProfileId);
    }
  }

  if (upserts.length === 0 && deletes.length === 0) {
    props.onClose();
    return;
  }

  const ok = await props.onApplySelection({
    upserts,
    deletes,
    expectedSourceId: props.sourceId,
    ...(openedConfigFingerprint.value
      ? { expectedConfigFingerprint: openedConfigFingerprint.value }
      : {}),
  });
  if (ok) props.onClose();
};

const submitSingleEdit = async () => {
  if (props.busy || !props.editingProfile) return;
  const model = singleForm.model.trim();
  if (!model) return;
  const ok = await props.onSaveSingleProfile(
    props.editingProfile.id,
    {
      sourceId: props.editingProfile.sourceId,
      model,
      maxOutputTokens: parseOptionalInt(singleForm.maxOutputTokens),
      reasoningEffort: singleForm.reasoningEffort || null,
      contextWindow: parseOptionalInt(singleForm.contextWindow),
      enableWebFetch: singleForm.enableWebFetch,
      enableCodeInterpreter: singleForm.enableCodeInterpreter,
      fileSearchVectorStoreId: singleForm.fileSearchVectorStoreId.trim() || null,
      setAsDefault: singleForm.setAsDefault,
    },
    openedConfigFingerprint.value,
  );
  if (ok) props.onClose();
};

const formatContextWindow = (tokens: number): string =>
  tokens >= 1000 ? `${Math.round(tokens / 1000)}K` : String(tokens);

const handleBackdropClick = (event: MouseEvent) => {
  if (event.target === dialogRef.value && !props.busy) props.onClose();
};
</script>

<template>
  <dialog
    ref="dialogRef"
    class="mui-api-dialog"
    :aria-label="mode === 'edit' && editingProfile
      ? t(messages.apiEditProfileTitle, editingProfile.id)
      : t(messages.apiModelPickerTitle, sourceId)"
    @cancel.prevent="!busy && onClose()"
    @click="handleBackdropClick"
  >
    <form
      v-if="open && mode === 'pick'"
      class="mui-api-dialog-body"
      @submit.prevent="void submitPick()"
    >
      <header class="mui-api-form-header">
        <div>
          <h3>{{ t(messages.apiModelPickerTitle, sourceId) }}</h3>
          <p class="mui-api-muted">{{ t(messages.apiModelPickerHint) }}</p>
        </div>
        <div class="mui-api-actions">
          <UiButton
            v-if="source?.supportsDiscovery !== false"
            variant="secondary"
            icon="refresh"
            :icon-size="13"
            :disabled="busy || discovering"
            @click="onRefreshModels(sourceId)"
          >{{ t(messages.apiDiscoverModels) }}</UiButton>
          <UiButton
            variant="ghost"
            icon="close"
            :icon-size="13"
            :disabled="busy"
            @click="onClose()"
          >{{ t(messages.apiCancel) }}</UiButton>
        </div>
      </header>

      <p v-if="discovering" role="status" class="mui-api-notice">
        <UiIcon name="refresh" :size="14" />
        <span>{{ t(messages.apiDiscoveringModels) }}</span>
      </p>
      <p v-else-if="discoveryFailure" role="alert" class="mui-api-notice mui-api-notice-warn">
        <UiIcon name="alert" :size="14" />
        <span>{{ t(messages.apiDiscoveryFallbackHint, discoveryFailure) }}</span>
      </p>

      <input
        v-if="rows.length > 6"
        v-model.trim="filterQuery"
        type="search"
        class="mui-api-input"
        :placeholder="t(messages.apiModelFilterPlaceholder)"
        :aria-label="t(messages.apiModelFilterPlaceholder)"
      />

      <ul v-if="filteredRows.length > 0" class="mui-api-picker-list">
        <li v-for="row in filteredRows" :key="row.key" class="mui-api-picker-item">
          <div class="mui-api-picker-row">
            <label class="mui-api-picker-check">
              <input
                v-model="row.selected"
                type="checkbox"
                :disabled="busy || !writable"
                @change="handleRowSelectedChange(row)"
              />
              <code>{{ row.model }}</code>
              <span
                v-if="row.profileId.toLowerCase() !== row.model.toLowerCase() && row.selected"
                class="mui-api-tag"
              >{{ row.profileId }}</span>
              <span v-if="row.setAsDefault" class="mui-api-status mui-api-status-ok">
                <UiIcon name="check" :size="12" />
                {{ t(messages.apiDefaultBadge) }}
              </span>
              <span v-if="row.discoveredContextWindow" class="mui-api-tag">
                {{ formatContextWindow(row.discoveredContextWindow) }}
              </span>
            </label>
            <UiButton
              v-if="writable"
              variant="ghost"
              icon="edit"
              :icon-size="13"
              :disabled="busy"
              @click="row.expanded = !row.expanded; if (row.expanded) row.selected = true;"
            >{{ row.expanded ? t(messages.apiHideCustomize) : t(messages.apiCustomizeModel) }}</UiButton>
          </div>

          <div v-if="row.expanded" class="mui-api-picker-editor">
            <div class="mui-api-grid">
              <label class="mui-api-field">
                <span>{{ t(messages.apiProfileIdLabel) }}</span>
                <input
                  v-model.trim="row.profileId"
                  type="text"
                  class="mui-api-input"
                  :disabled="row.existingProfileId !== null || busy"
                  @input="row.customized = true"
                />
              </label>
              <label class="mui-api-field">
                <span>{{ t(messages.apiReasoningEffortLabel) }}</span>
                <select
                  v-model="row.reasoningEffort"
                  class="mui-api-input"
                  :disabled="busy"
                  @change="row.customized = true"
                >
                  <option value="">{{ t(messages.apiDefaultOption) }}</option>
                  <option value="none">none</option>
                  <option value="minimal">minimal</option>
                  <option value="low">low</option>
                  <option value="medium">medium</option>
                  <option value="high">high</option>
                  <option value="xhigh">xhigh</option>
                  <option value="max">max</option>
                </select>
              </label>
            </div>
            <div class="mui-api-grid">
              <label class="mui-api-field">
                <span>{{ t(messages.apiMaxOutputTokensLabel) }}</span>
                <input
                  v-model.trim="row.maxOutputTokens"
                  type="number"
                  min="1"
                  class="mui-api-input"
                  :disabled="busy"
                  @input="row.customized = true"
                />
              </label>
              <label class="mui-api-field">
                <span>{{ t(messages.apiContextWindowLabel) }}</span>
                <input
                  v-model.trim="row.contextWindow"
                  type="number"
                  min="1"
                  class="mui-api-input"
                  :disabled="busy"
                  @input="row.customized = true"
                />
              </label>
            </div>
            <label class="mui-api-field">
              <span>{{ t(messages.apiFileSearchVectorStoreLabel) }}</span>
              <input
                v-model.trim="row.fileSearchVectorStoreId"
                type="text"
                class="mui-api-input"
                :disabled="busy"
                @input="row.customized = true"
              />
            </label>
            <div class="mui-api-actions">
              <label class="mui-api-check">
                <input
                  v-model="row.enableWebFetch"
                  type="checkbox"
                  :disabled="busy"
                  @change="row.customized = true"
                />
                <span>{{ t(messages.apiEnableWebFetchLabel) }}</span>
              </label>
              <label class="mui-api-check">
                <input
                  v-model="row.enableCodeInterpreter"
                  type="checkbox"
                  :disabled="busy"
                  @change="row.customized = true"
                />
                <span>{{ t(messages.apiEnableCodeInterpreterLabel) }}</span>
              </label>
              <label class="mui-api-check">
                <input
                  :checked="row.setAsDefault"
                  :name="defaultRadioGroupName"
                  type="radio"
                  :disabled="busy"
                  @change="selectDefaultRow(row)"
                />
                <span>{{ t(messages.apiSetAsDefaultLabel) }}</span>
              </label>
            </div>
          </div>
        </li>
      </ul>
      <p v-else-if="!discovering" class="mui-api-muted">
        {{ filterQuery ? t(messages.apiNoMatchingModels) : t(messages.apiNoDiscoveredModels) }}
      </p>

      <div v-if="writable" class="mui-api-inline">
        <input
          v-model.trim="customModelInput"
          type="text"
          class="mui-api-input"
          :disabled="busy"
          :placeholder="t(messages.apiCustomModelPlaceholder)"
          @keydown.enter.prevent="addCustomModel()"
        />
        <UiButton
          variant="secondary"
          icon="plus"
          :icon-size="13"
          :disabled="!customModelInput || busy"
          @click="addCustomModel()"
        >{{ t(messages.apiAddCustomModel) }}</UiButton>
      </div>

      <p v-if="validationError" role="alert" class="mui-api-notice mui-api-notice-error">
        <UiIcon name="alert" :size="14" />
        <span>{{ validationError }}</span>
      </p>
      <p v-else-if="submitError" role="alert" class="mui-api-notice mui-api-notice-error">
        <UiIcon name="alert" :size="14" />
        <span>{{ submitError }}</span>
      </p>

      <footer class="mui-api-dialog-footer">
        <span class="mui-api-meta">{{ t(messages.apiSelectedModelsCount, selectedCount) }}</span>
        <div class="mui-api-actions">
          <UiButton variant="ghost" :disabled="busy" @click="onClose()">
            {{ t(messages.apiCancel) }}
          </UiButton>
          <UiButton
            v-if="writable"
            type="submit"
            variant="primary"
            icon="check"
            :icon-size="13"
            :disabled="busy || Boolean(validationError)"
          >{{ t(messages.apiApplyModels) }}</UiButton>
        </div>
      </footer>
    </form>

    <form
      v-else-if="open && mode === 'edit' && editingProfile"
      class="mui-api-dialog-body"
      data-mode="edit"
      @submit.prevent="void submitSingleEdit()"
    >
      <header class="mui-api-form-header">
        <div>
          <h3>{{ t(messages.apiEditProfileTitle, editingProfile.id) }}</h3>
          <p class="mui-api-meta">{{ editingProfile.sourceId }} · {{ editingProfile.provider }}</p>
        </div>
        <UiButton
          variant="ghost"
          icon="close"
          :icon-size="13"
          :disabled="busy"
          @click="onClose()"
        >{{ t(messages.apiCancel) }}</UiButton>
      </header>

      <label class="mui-api-field">
        <span>{{ t(messages.apiModelIdLabel) }}</span>
        <input
          v-model.trim="singleForm.model"
          type="text"
          class="mui-api-input"
          required
          :disabled="busy"
          :placeholder="t(messages.apiModelIdPlaceholder)"
        />
      </label>

      <div class="mui-api-grid">
        <label class="mui-api-field">
          <span>{{ t(messages.apiReasoningEffortLabel) }}</span>
          <select v-model="singleForm.reasoningEffort" class="mui-api-input" :disabled="busy">
            <option value="">{{ t(messages.apiDefaultOption) }}</option>
            <option value="none">none</option>
            <option value="minimal">minimal</option>
            <option value="low">low</option>
            <option value="medium">medium</option>
            <option value="high">high</option>
            <option value="xhigh">xhigh</option>
            <option value="max">max</option>
          </select>
        </label>
        <label class="mui-api-field">
          <span>{{ t(messages.apiMaxOutputTokensLabel) }}</span>
          <input
            v-model.trim="singleForm.maxOutputTokens"
            type="number"
            min="1"
            class="mui-api-input"
            :disabled="busy"
          />
        </label>
      </div>

      <details class="mui-api-details">
        <summary>{{ t(messages.apiAdvancedOptions) }}</summary>
        <div class="mui-api-grid">
          <label class="mui-api-field">
            <span>{{ t(messages.apiContextWindowLabel) }}</span>
            <input
              v-model.trim="singleForm.contextWindow"
              type="number"
              min="1"
              class="mui-api-input"
              :disabled="busy"
            />
          </label>
          <label class="mui-api-field">
            <span>{{ t(messages.apiFileSearchVectorStoreLabel) }}</span>
            <input
              v-model.trim="singleForm.fileSearchVectorStoreId"
              type="text"
              class="mui-api-input"
              :disabled="busy"
            />
          </label>
        </div>
        <label class="mui-api-check">
          <input v-model="singleForm.enableWebFetch" type="checkbox" :disabled="busy" />
          <span>{{ t(messages.apiEnableWebFetchLabel) }}</span>
        </label>
        <label class="mui-api-check">
          <input v-model="singleForm.enableCodeInterpreter" type="checkbox" :disabled="busy" />
          <span>{{ t(messages.apiEnableCodeInterpreterLabel) }}</span>
        </label>
      </details>

      <label class="mui-api-check">
        <input
          v-model="singleForm.setAsDefault"
          type="checkbox"
          :disabled="busy || editingProfile.isDefault"
        />
        <span>{{ t(messages.apiSetAsDefaultLabel) }}</span>
      </label>

      <p v-if="submitError" role="alert" class="mui-api-notice mui-api-notice-error">
        <UiIcon name="alert" :size="14" />
        <span>{{ submitError }}</span>
      </p>

      <footer class="mui-api-dialog-footer">
        <span />
        <div class="mui-api-actions">
          <UiButton variant="ghost" :disabled="busy" @click="onClose()">
            {{ t(messages.apiCancel) }}
          </UiButton>
          <UiButton
            type="submit"
            variant="primary"
            icon="check"
            :icon-size="13"
            :disabled="busy"
          >{{ t(messages.apiSaveProfile) }}</UiButton>
        </div>
      </footer>
    </form>
  </dialog>
</template>

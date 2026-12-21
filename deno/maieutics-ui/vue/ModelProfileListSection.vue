<script setup lang="ts">
import { computed, reactive, ref, watch } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import type {
  ProviderProfile,
  ProviderProfileUpsertRequest,
  ProviderSource,
} from "../../maieutics-frontend/frontendProtocol.ts";
import UiButton from "./UiButton.vue";
import UiIcon from "./UiIcon.vue";

export interface ProfileDraftSeed {
  readonly nonce: number;
  readonly sourceId: string;
  readonly model: string;
}

const props = defineProps<{
  profiles: readonly ProviderProfile[];
  sources: readonly ProviderSource[];
  discoveredBySource: Readonly<Record<string, readonly string[]>>;
  writable: boolean;
  busy: boolean;
  discoveringSource: string | null;
  seed?: ProfileDraftSeed | null;
  localize?: ConversationLocalizer;
  onSaveProfile: (profileId: string, request: ProviderProfileUpsertRequest) => Promise<boolean>;
  onDeleteProfile: (profile: ProviderProfile) => void;
  onSetDefault: (profileId: string) => void;
  onDiscoverModels: (sourceId: string) => void;
}>();

const t: ConversationLocalizer = (message, ...args) =>
  (props.localize ?? formatConversationMessage)(message, ...args);

const formOpen = ref(false);
const editingId = ref<string | null>(null);
const form = reactive({
  id: "",
  sourceId: "",
  model: "",
  maxOutputTokens: "",
  reasoningEffort: "",
  contextWindow: "",
  enableWebFetch: false,
  enableCodeInterpreter: false,
  fileSearchVectorStoreId: "",
  setAsDefault: false,
});

const selectedSourceModels = computed<readonly string[]>(() => {
  const sourceId = form.sourceId;
  if (!sourceId) return [];
  const live = props.discoveredBySource[sourceId];
  if (live?.length) return live;
  const source = props.sources.find((item) => item.id.toLowerCase() === sourceId.toLowerCase());
  return source?.cachedModels ?? [];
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

const uniqueId = (base: string): string => {
  const safe = sanitizeId(base);
  const existing = new Set(props.profiles.map((p) => p.id.toLowerCase()));
  if (!existing.has(safe)) return safe;
  for (let i = 2; i < 100; i++) {
    const candidate = `${safe}-${i}`.slice(0, 64);
    if (!existing.has(candidate)) return candidate;
  }
  return safe;
};

const openNew = (sourceId?: string, model?: string) => {
  editingId.value = null;
  const resolvedSource = sourceId || props.sources[0]?.id || "";
  const editableCount = props.profiles.filter((p) => p.editable).length;
  form.sourceId = resolvedSource;
  form.model = model ?? "";
  form.id = model
    ? uniqueId(model)
    : editableCount === 0
    ? "default"
    : uniqueId(resolvedSource || "profile");
  form.maxOutputTokens = "";
  form.reasoningEffort = "";
  form.contextWindow = "";
  form.enableWebFetch = false;
  form.enableCodeInterpreter = false;
  form.fileSearchVectorStoreId = "";
  form.setAsDefault = editableCount === 0;
  formOpen.value = true;
};

const openEdit = (profile: ProviderProfile) => {
  editingId.value = profile.id;
  form.id = profile.id;
  form.sourceId = profile.sourceId;
  form.model = profile.model;
  form.maxOutputTokens = profile.maxOutputTokens ? String(profile.maxOutputTokens) : "";
  form.reasoningEffort = profile.reasoningEffort ?? "";
  form.contextWindow = profile.contextWindow ? String(profile.contextWindow) : "";
  form.enableWebFetch = profile.enableWebFetch;
  form.enableCodeInterpreter = profile.enableCodeInterpreter;
  form.fileSearchVectorStoreId = profile.fileSearchVectorStoreId ?? "";
  form.setAsDefault = profile.isDefault;
  formOpen.value = true;
};

watch(
  () => props.seed?.nonce,
  () => {
    if (props.seed) openNew(props.seed.sourceId, props.seed.model);
  },
);

const parseOptionalInt = (raw: string): number | null => {
  const trimmed = raw.trim();
  if (!trimmed) return null;
  const parsed = Number.parseInt(trimmed, 10);
  return Number.isFinite(parsed) ? parsed : null;
};

const submit = async () => {
  const id = (editingId.value ?? form.id).trim();
  if (!id || !form.sourceId || !form.model.trim() || props.busy) return;
  const request: ProviderProfileUpsertRequest = {
    sourceId: form.sourceId,
    model: form.model.trim(),
    maxOutputTokens: parseOptionalInt(form.maxOutputTokens),
    reasoningEffort: form.reasoningEffort || null,
    contextWindow: parseOptionalInt(form.contextWindow),
    enableWebFetch: form.enableWebFetch,
    enableCodeInterpreter: form.enableCodeInterpreter,
    fileSearchVectorStoreId: form.fileSearchVectorStoreId.trim() || null,
    setAsDefault: form.setAsDefault,
  };
  const saved = await props.onSaveProfile(id, request);
  if (saved) formOpen.value = false;
};
</script>

<template>
  <section class="mui-api-section" :aria-label="t(messages.apiProfilesTitle)">
    <header class="mui-api-section-header mui-api-section-header-row">
      <div>
        <h3>{{ t(messages.apiProfilesTitle) }}</h3>
        <p class="mui-api-muted">{{ t(messages.apiProfilesHint) }}</p>
      </div>
      <UiButton
        v-if="writable && !formOpen"
        variant="primary"
        icon="plus"
        :icon-size="13"
        :disabled="busy || sources.length === 0"
        @click="openNew()"
      >{{ t(messages.apiAddProfile) }}</UiButton>
    </header>

    <form v-if="formOpen" class="mui-api-surface" @submit.prevent="void submit()">
      <header class="mui-api-form-header">
        <h4>{{ editingId ? t(messages.apiEditProfileTitle, editingId) : t(messages.apiNewProfileTitle) }}</h4>
        <UiButton variant="ghost" icon="close" :icon-size="13" @click="formOpen = false">
          {{ t(messages.apiCancel) }}
        </UiButton>
      </header>

      <div class="mui-api-grid">
        <label class="mui-api-field">
          <span>{{ t(messages.apiProfileIdLabel) }}</span>
          <input
            v-model.trim="form.id"
            type="text"
            class="mui-api-input"
            required
            :disabled="editingId !== null || busy"
            :placeholder="t(messages.apiProfileIdPlaceholder)"
          />
        </label>
        <label class="mui-api-field">
          <span>{{ t(messages.apiSourceLabel) }}</span>
          <div class="mui-api-inline">
            <select v-model="form.sourceId" class="mui-api-input" required :disabled="busy">
              <option v-for="source in sources" :key="source.id" :value="source.id">
                {{ source.id }} ({{ source.provider }})
              </option>
            </select>
            <UiButton
              v-if="form.sourceId"
              variant="secondary"
              icon="refresh"
              :icon-size="13"
              :disabled="busy || discoveringSource === form.sourceId"
              @click="onDiscoverModels(form.sourceId)"
            >{{ t(messages.apiDiscoverModels) }}</UiButton>
          </div>
        </label>
      </div>

      <label class="mui-api-field">
        <span>{{ t(messages.apiModelIdLabel) }}</span>
        <input
          v-model.trim="form.model"
          type="text"
          class="mui-api-input"
          list="mui-api-model-suggestions"
          required
          :disabled="busy"
          :placeholder="t(messages.apiModelIdPlaceholder)"
        />
        <datalist id="mui-api-model-suggestions">
          <option v-for="modelId in selectedSourceModels" :key="modelId" :value="modelId" />
        </datalist>
      </label>

      <div class="mui-api-grid">
        <label class="mui-api-field">
          <span>{{ t(messages.apiReasoningEffortLabel) }}</span>
          <select v-model="form.reasoningEffort" class="mui-api-input" :disabled="busy">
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
            v-model.trim="form.maxOutputTokens"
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
              v-model.trim="form.contextWindow"
              type="number"
              min="1"
              class="mui-api-input"
              :disabled="busy"
            />
          </label>
          <label class="mui-api-field">
            <span>{{ t(messages.apiFileSearchVectorStoreLabel) }}</span>
            <input
              v-model.trim="form.fileSearchVectorStoreId"
              type="text"
              class="mui-api-input"
              :disabled="busy"
            />
          </label>
        </div>
        <label class="mui-api-check">
          <input v-model="form.enableWebFetch" type="checkbox" :disabled="busy" />
          <span>{{ t(messages.apiEnableWebFetchLabel) }}</span>
        </label>
        <label class="mui-api-check">
          <input v-model="form.enableCodeInterpreter" type="checkbox" :disabled="busy" />
          <span>{{ t(messages.apiEnableCodeInterpreterLabel) }}</span>
        </label>
      </details>

      <label class="mui-api-check">
        <input v-model="form.setAsDefault" type="checkbox" :disabled="busy" />
        <span>{{ t(messages.apiSetAsDefaultLabel) }}</span>
      </label>

      <div class="mui-api-actions">
        <UiButton type="submit" variant="primary" icon="check" :icon-size="13" :disabled="busy">
          {{ t(messages.apiSaveProfile) }}
        </UiButton>
        <UiButton variant="ghost" :disabled="busy" @click="formOpen = false">
          {{ t(messages.apiCancel) }}
        </UiButton>
      </div>
    </form>

    <ul v-if="profiles.length" class="mui-api-list">
      <li v-for="profile in profiles" :key="profile.id" class="mui-api-row">
        <div class="mui-api-row-info">
          <div class="mui-api-row-title">
            <strong>{{ profile.id }}</strong>
            <span v-if="profile.isDefault" class="mui-api-status mui-api-status-ok">
              <UiIcon name="check" :size="12" />
              {{ t(messages.apiDefaultBadge) }}
            </span>
            <span v-if="profile.synthetic" class="mui-api-tag">
              {{ t(messages.apiSyntheticBadge) }}
            </span>
            <span class="mui-api-tag mui-api-tag-accent">{{ profile.provider }}</span>
          </div>
          <p class="mui-api-meta">
            {{ profile.sourceId }} · <code>{{ profile.model }}</code>
            <template v-if="profile.reasoningEffort"> · {{ profile.reasoningEffort }}</template>
            <template v-if="profile.maxOutputTokens"> · max {{ profile.maxOutputTokens }}</template>
          </p>
        </div>
        <div class="mui-api-actions">
          <UiButton
            v-if="writable && !profile.isDefault"
            variant="secondary"
            icon="check"
            :icon-size="13"
            :disabled="busy"
            @click="onSetDefault(profile.id)"
          >{{ t(messages.apiSetDefault) }}</UiButton>
          <UiButton
            v-if="profile.editable"
            variant="ghost"
            icon="edit"
            :icon-size="13"
            :disabled="busy"
            @click="openEdit(profile)"
          >{{ t(messages.edit) }}</UiButton>
          <UiButton
            v-if="profile.editable"
            variant="ghost"
            icon="trash"
            :icon-size="13"
            :disabled="busy"
            @click="onDeleteProfile(profile)"
          >{{ t(messages.apiDelete) }}</UiButton>
        </div>
      </li>
    </ul>
    <p v-else-if="!formOpen" class="mui-api-muted">{{ t(messages.apiNoProfiles) }}</p>
  </section>
</template>

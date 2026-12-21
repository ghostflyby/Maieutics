<script setup lang="ts">
import { computed, reactive, ref } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import type {
  EndpointProbe,
  ProviderProfile,
  ProviderSource,
  ProviderSourceUpsertRequest,
} from "../../maieutics-frontend/frontendProtocol.ts";
import ProviderModelList from "./ProviderModelList.vue";
import UiButton from "./UiButton.vue";
import UiIcon from "./UiIcon.vue";

type SourcePreset = "openai" | "openai-compat" | "azure" | "anthropic" | "google";

const props = defineProps<{
  sources: readonly ProviderSource[];
  allSourceIds: readonly string[];
  profilesBySource: Readonly<Record<string, readonly ProviderProfile[]>>;
  probesBySource: Readonly<Record<string, EndpointProbe>>;
  writable: boolean;
  busy: boolean;
  discoveringSource: string | null;
  probingSource: string | null;
  localize?: ConversationLocalizer;
  onSaveSource: (
    sourceId: string,
    request: ProviderSourceUpsertRequest,
    isNew: boolean,
  ) => Promise<boolean>;
  onDeleteSource: (source: ProviderSource) => void;
  onSelectModels: (sourceId: string) => void;
  onProbeSource: (sourceId: string) => void;
  onSetDefault: (profileId: string) => void;
  onEditProfile: (profile: ProviderProfile) => void;
  onDeleteProfile: (profile: ProviderProfile) => void;
}>();

const t: ConversationLocalizer = (message, ...args) =>
  (props.localize ?? formatConversationMessage)(message, ...args);

const formOpen = ref(false);
const editingId = ref<string | null>(null);
const preset = ref<SourcePreset>("openai");
const form = reactive({
  id: "",
  provider: "OpenAI" as "OpenAI" | "Anthropic" | "Google",
  apiKey: "",
  endpoint: "",
  vendor: "",
  apiFlavor: "Responses" as "Responses" | "ChatCompletions",
  authentication: "ApiKey" as "ApiKey" | "EntraId",
  deployment: "",
  apiVersion: "",
  requestReasoningSummary: false,
  maxOutputTokens: "",
  reasoningEffort: "",
  thinkingBudgetTokens: "",
  thinkingEffort: "",
  thinkingLevel: "",
  promptCaching: true,
  includeThoughts: true,
  googleSearch: true,
  cachedContent: "",
  hasExistingKey: false,
});

const endpointPlaceholder = computed(() => {
  if (form.provider === "Anthropic") return t(messages.apiEndpointPlaceholderAnthropic);
  if (form.provider === "Google") return t(messages.apiEndpointPlaceholderGemini);
  if (preset.value === "azure") return t(messages.apiEndpointPlaceholderAzure);
  if (preset.value === "openai-compat") return t(messages.apiEndpointPlaceholderCompat);
  return t(messages.apiEndpointPlaceholderOpenAi);
});

const credentialLabel = (source: ProviderSource) => {
  switch (source.credentialSource) {
    case "secret-store":
      return t(messages.apiCredSecretStore);
    case "config-plaintext":
      return t(messages.apiCredPlaintext);
    case "environment":
      return t(messages.apiCredEnvironment);
    case "entra-id":
      return t(messages.apiCredEntraId);
    case "oauth":
      return t(messages.apiCredOAuth);
    case "plugin":
      return t(messages.apiCredPlugin);
    default:
      return t(messages.apiCredNone);
  }
};

const originLabel = (origin: string) => {
  switch (origin) {
    case "config":
      return t(messages.apiOriginConfig);
    case "environment":
      return t(messages.apiOriginEnvironment);
    case "chatgpt":
      return t(messages.apiOriginChatGpt);
    case "plugin":
      return t(messages.apiOriginPlugin);
    default:
      return origin;
  }
};

const uniqueId = (base: string): string => {
  const existing = new Set(props.allSourceIds.map((id) => id.toLowerCase()));
  if (!existing.has(base)) return base;
  for (let i = 2; i < 100; i++) {
    const candidate = `${base}-${i}`;
    if (!existing.has(candidate)) return candidate;
  }
  return `${base}-${Date.now().toString(36)}`;
};

const openNew = (selected: SourcePreset) => {
  editingId.value = null;
  preset.value = selected;
  form.apiKey = "";
  form.endpoint = "";
  form.vendor = "";
  form.deployment = "";
  form.apiVersion = "";
  form.requestReasoningSummary = false;
  form.maxOutputTokens = "";
  form.reasoningEffort = "";
  form.thinkingBudgetTokens = "";
  form.thinkingEffort = "";
  form.thinkingLevel = "";
  form.promptCaching = true;
  form.includeThoughts = true;
  form.googleSearch = true;
  form.cachedContent = "";
  form.hasExistingKey = false;

  if (selected === "openai") {
    form.id = uniqueId("openai");
    form.provider = "OpenAI";
    form.apiFlavor = "Responses";
    form.authentication = "ApiKey";
  } else if (selected === "openai-compat") {
    form.id = uniqueId("openai-compat");
    form.provider = "OpenAI";
    form.apiFlavor = "ChatCompletions";
    form.authentication = "ApiKey";
  } else if (selected === "azure") {
    form.id = uniqueId("azure-openai");
    form.provider = "OpenAI";
    form.apiFlavor = "Responses";
    form.authentication = "ApiKey";
    form.apiVersion = "2025-04-01-preview";
  } else if (selected === "anthropic") {
    form.id = uniqueId("anthropic");
    form.provider = "Anthropic";
  } else {
    form.id = uniqueId("google");
    form.provider = "Google";
  }
  formOpen.value = true;
};

const openEdit = (source: ProviderSource) => {
  editingId.value = source.id;
  preset.value = source.provider === "Anthropic"
    ? "anthropic"
    : source.provider === "Google"
    ? "google"
    : source.deployment || source.apiVersion || source.authentication === "EntraId"
    ? "azure"
    : source.endpoint
    ? "openai-compat"
    : "openai";
  form.id = source.id;
  form.provider = source.provider === "Anthropic" || source.provider === "Google"
    ? source.provider
    : "OpenAI";
  form.apiKey = "";
  form.endpoint = source.endpoint ?? "";
  form.vendor = source.vendor ?? "";
  form.apiFlavor = source.apiFlavor === "ChatCompletions" ? "ChatCompletions" : "Responses";
  form.authentication = source.authentication === "EntraId" ? "EntraId" : "ApiKey";
  form.deployment = source.deployment ?? "";
  form.apiVersion = source.apiVersion ?? "";
  form.requestReasoningSummary = source.requestReasoningSummary ?? false;
  form.maxOutputTokens = source.maxOutputTokens ? String(source.maxOutputTokens) : "";
  form.reasoningEffort = source.reasoningEffort ?? "";
  form.thinkingBudgetTokens = source.thinkingBudgetTokens
    ? String(source.thinkingBudgetTokens)
    : "";
  form.thinkingEffort = source.thinkingEffort ?? "";
  form.thinkingLevel = source.thinkingLevel ?? "";
  form.promptCaching = source.promptCaching ?? true;
  form.includeThoughts = source.includeThoughts ?? true;
  form.googleSearch = source.googleSearch ?? true;
  form.cachedContent = source.cachedContent ?? "";
  form.hasExistingKey = source.hasApiKey;
  formOpen.value = true;
};

const parseOptionalInt = (raw: string): number | null => {
  const trimmed = raw.trim();
  if (!trimmed) return null;
  const parsed = Number.parseInt(trimmed, 10);
  return Number.isFinite(parsed) ? parsed : null;
};

const submit = async () => {
  const id = (editingId.value ?? form.id).trim();
  if (!id || props.busy) return;
  const request: ProviderSourceUpsertRequest = {
    provider: form.provider,
    apiKey: form.apiKey.trim() || null,
    endpoint: form.endpoint.trim() || null,
    vendor: form.vendor.trim() || null,
    maxOutputTokens: parseOptionalInt(form.maxOutputTokens),
  };
  if (form.provider === "OpenAI") {
    request.apiFlavor = form.apiFlavor;
    request.authentication = form.authentication;
    request.deployment = form.deployment.trim() || null;
    request.apiVersion = form.apiVersion.trim() || null;
    request.requestReasoningSummary = form.requestReasoningSummary;
    request.reasoningEffort = form.reasoningEffort || null;
  } else if (form.provider === "Anthropic") {
    request.promptCaching = form.promptCaching;
    request.thinkingEffort = form.thinkingEffort || null;
    request.thinkingBudgetTokens = parseOptionalInt(form.thinkingBudgetTokens);
  } else if (form.provider === "Google") {
    request.includeThoughts = form.includeThoughts;
    request.googleSearch = form.googleSearch;
    request.thinkingLevel = form.thinkingLevel || null;
    request.thinkingBudgetTokens = parseOptionalInt(form.thinkingBudgetTokens);
    request.cachedContent = form.cachedContent.trim() || null;
  }

  const isNew = editingId.value === null;
  const saved = await props.onSaveSource(id, request, isNew);
  if (saved) {
    formOpen.value = false;
    form.apiKey = "";
  }
};

const formatProbe = (probe: EndpointProbe): string => {
  const caps: string[] = [];
  if (probe.responses) caps.push("Responses");
  if (probe.chatCompletions) caps.push("ChatCompletions");
  if (probe.functionCalling) caps.push("Tools");
  if (probe.reasoning) caps.push("Reasoning");
  if (probe.imageInput) caps.push("Vision");
  if (probe.promptCaching) caps.push("Caching");
  if (probe.applyPatch) caps.push("ApplyPatch");
  if (caps.length === 0) return probe.detail || t(messages.apiProbeNoCapabilities);
  return t(messages.apiProbeSummary, `${probe.model} · ${caps.join(", ")}`);
};

const profilesFor = (sourceId: string): readonly ProviderProfile[] =>
  props.profilesBySource[sourceId.toLowerCase()] ?? [];
</script>

<template>
  <section class="mui-api-section" :aria-label="t(messages.apiProvidersTitle)">
    <header class="mui-api-section-header">
      <h3>{{ t(messages.apiProvidersTitle) }}</h3>
      <p class="mui-api-muted">{{ t(messages.apiProvidersHint) }}</p>
    </header>

    <div v-if="writable && !formOpen" class="mui-api-actions">
      <UiButton variant="primary" icon="plus" :icon-size="13" :disabled="busy"
        @click="openNew('openai')">
        {{ t(messages.apiAddOpenAi) }}
      </UiButton>
      <UiButton variant="secondary" icon="plus" :icon-size="13" :disabled="busy"
        @click="openNew('openai-compat')">
        {{ t(messages.apiAddOpenAiCompat) }}
      </UiButton>
      <UiButton variant="secondary" icon="plus" :icon-size="13" :disabled="busy"
        @click="openNew('azure')">
        {{ t(messages.apiAddAzureOpenAi) }}
      </UiButton>
      <UiButton variant="secondary" icon="plus" :icon-size="13" :disabled="busy"
        @click="openNew('anthropic')">
        {{ t(messages.apiAddAnthropic) }}
      </UiButton>
      <UiButton variant="secondary" icon="plus" :icon-size="13" :disabled="busy"
        @click="openNew('google')">
        {{ t(messages.apiAddGemini) }}
      </UiButton>
    </div>

    <form v-if="formOpen" class="mui-api-surface" @submit.prevent="void submit()">
      <header class="mui-api-form-header">
        <h4>{{ editingId ? t(messages.apiEditSourceTitle, editingId) : t(messages.apiNewSourceTitle) }}</h4>
        <UiButton variant="ghost" icon="close" :icon-size="13" @click="formOpen = false">
          {{ t(messages.apiCancel) }}
        </UiButton>
      </header>

      <div class="mui-api-grid">
        <label class="mui-api-field">
          <span>{{ t(messages.apiSourceIdLabel) }}</span>
          <input
            v-model.trim="form.id"
            type="text"
            class="mui-api-input"
            required
            :disabled="editingId !== null || busy"
            :placeholder="t(messages.apiSourceIdPlaceholder)"
          />
        </label>
        <label class="mui-api-field">
          <span>{{ t(messages.apiProviderLabel) }}</span>
          <select v-model="form.provider" class="mui-api-input" :disabled="busy">
            <option value="OpenAI">{{ t(messages.apiProviderOpenAi) }}</option>
            <option value="Anthropic">{{ t(messages.apiProviderAnthropic) }}</option>
            <option value="Google">{{ t(messages.apiProviderGoogle) }}</option>
          </select>
        </label>
      </div>

      <div v-if="form.provider === 'OpenAI'" class="mui-api-grid">
        <label class="mui-api-field">
          <span>{{ t(messages.apiFlavorLabel) }}</span>
          <select v-model="form.apiFlavor" class="mui-api-input" :disabled="busy">
            <option value="Responses">Responses</option>
            <option value="ChatCompletions">ChatCompletions</option>
          </select>
        </label>
        <label class="mui-api-field">
          <span>{{ t(messages.apiAuthModeLabel) }}</span>
          <select v-model="form.authentication" class="mui-api-input" :disabled="busy">
            <option value="ApiKey">{{ t(messages.apiAuthApiKey) }}</option>
            <option value="EntraId">{{ t(messages.apiAuthEntraId) }}</option>
          </select>
        </label>
      </div>

      <label
        v-if="!(form.provider === 'OpenAI' && form.authentication === 'EntraId')"
        class="mui-api-field"
      >
        <span>{{ t(messages.apiKeyLabel) }}</span>
        <input
          v-model="form.apiKey"
          type="password"
          autocomplete="off"
          class="mui-api-input"
          :disabled="busy"
          :placeholder="form.hasExistingKey ? t(messages.apiKeyPlaceholderKeep) : t(messages.apiKeyPlaceholderNew)"
        />
      </label>

      <label class="mui-api-field">
        <span>{{ t(messages.apiEndpointLabel) }}</span>
        <input
          v-model.trim="form.endpoint"
          type="url"
          class="mui-api-input"
          :disabled="busy"
          :placeholder="endpointPlaceholder"
        />
      </label>

      <div
        v-if="form.provider === 'OpenAI' && (preset === 'azure' || form.deployment || form.apiVersion)"
        class="mui-api-grid"
      >
        <label class="mui-api-field">
          <span>{{ t(messages.apiDeploymentLabel) }}</span>
          <input v-model.trim="form.deployment" type="text" class="mui-api-input"
            :disabled="busy" />
        </label>
        <label class="mui-api-field">
          <span>{{ t(messages.apiVersionLabel) }}</span>
          <input v-model.trim="form.apiVersion" type="text" class="mui-api-input"
            :disabled="busy" />
        </label>
      </div>

      <details class="mui-api-details">
        <summary>{{ t(messages.apiAdvancedOptions) }}</summary>
        <div class="mui-api-grid">
          <label class="mui-api-field">
            <span>{{ t(messages.apiVendorLabel) }}</span>
            <input v-model.trim="form.vendor" type="text" class="mui-api-input" :disabled="busy" />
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

        <template v-if="form.provider === 'OpenAI'">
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
            <label v-if="preset !== 'azure'" class="mui-api-field">
              <span>{{ t(messages.apiDeploymentLabel) }}</span>
              <input v-model.trim="form.deployment" type="text" class="mui-api-input"
                :disabled="busy" />
            </label>
          </div>
          <label v-if="form.apiFlavor === 'Responses'" class="mui-api-check">
            <input v-model="form.requestReasoningSummary" type="checkbox" :disabled="busy" />
            <span>{{ t(messages.apiRequestReasoningSummaryLabel) }}</span>
          </label>
        </template>

        <template v-else-if="form.provider === 'Anthropic'">
          <div class="mui-api-grid">
            <label class="mui-api-field">
              <span>{{ t(messages.apiThinkingEffortLabel) }}</span>
              <select v-model="form.thinkingEffort" class="mui-api-input" :disabled="busy">
                <option value="">{{ t(messages.apiDefaultOption) }}</option>
                <option value="none">none</option>
                <option value="low">low</option>
                <option value="medium">medium</option>
                <option value="high">high</option>
              </select>
            </label>
            <label class="mui-api-field">
              <span>{{ t(messages.apiThinkingBudgetLabel) }}</span>
              <input
                v-model.trim="form.thinkingBudgetTokens"
                type="number"
                min="1024"
                class="mui-api-input"
                :disabled="busy"
              />
            </label>
          </div>
          <label class="mui-api-check">
            <input v-model="form.promptCaching" type="checkbox" :disabled="busy" />
            <span>{{ t(messages.apiPromptCachingLabel) }}</span>
          </label>
        </template>

        <template v-else-if="form.provider === 'Google'">
          <div class="mui-api-grid">
            <label class="mui-api-field">
              <span>{{ t(messages.apiThinkingLevelLabel) }}</span>
              <select v-model="form.thinkingLevel" class="mui-api-input" :disabled="busy">
                <option value="">{{ t(messages.apiDefaultOption) }}</option>
                <option value="none">none</option>
                <option value="low">low</option>
                <option value="medium">medium</option>
                <option value="high">high</option>
              </select>
            </label>
            <label class="mui-api-field">
              <span>{{ t(messages.apiThinkingBudgetLabel) }}</span>
              <input
                v-model.trim="form.thinkingBudgetTokens"
                type="number"
                min="0"
                class="mui-api-input"
                :disabled="busy"
              />
            </label>
          </div>
          <label class="mui-api-field">
            <span>{{ t(messages.apiCachedContentLabel) }}</span>
            <input v-model.trim="form.cachedContent" type="text" class="mui-api-input"
              :disabled="busy" />
          </label>
          <label class="mui-api-check">
            <input v-model="form.includeThoughts" type="checkbox" :disabled="busy" />
            <span>{{ t(messages.apiIncludeThoughtsLabel) }}</span>
          </label>
          <label class="mui-api-check">
            <input v-model="form.googleSearch" type="checkbox" :disabled="busy" />
            <span>{{ t(messages.apiGoogleSearchLabel) }}</span>
          </label>
        </template>
      </details>

      <div class="mui-api-actions">
        <UiButton type="submit" variant="primary" icon="check" :icon-size="13" :disabled="busy">
          {{ t(messages.apiSaveSource) }}
        </UiButton>
        <UiButton variant="ghost" :disabled="busy" @click="formOpen = false">
          {{ t(messages.apiCancel) }}
        </UiButton>
      </div>
    </form>

    <ul v-if="sources.length" class="mui-api-list">
      <li v-for="source in sources" :key="source.id" class="mui-api-row mui-api-row-stack">
        <div class="mui-api-row-line">
          <div class="mui-api-row-info">
            <div class="mui-api-row-title">
              <strong>{{ source.id }}</strong>
              <span class="mui-api-tag mui-api-tag-accent">{{ source.provider }}</span>
              <span class="mui-api-tag">{{ originLabel(source.origin) }}</span>
              <span
                class="mui-api-status"
                :class="source.hasApiKey || source.credentialSource === 'entra-id' ? 'mui-api-status-ok' : 'mui-api-status-error'"
              >
                <UiIcon
                  :name="source.hasApiKey || source.credentialSource === 'entra-id' ? 'check' : 'alert'"
                  :size="12"
                />
                {{ credentialLabel(source) }}
              </span>
              <span v-if="source.apiFlavor" class="mui-api-tag">{{ source.apiFlavor }}</span>
            </div>
            <p v-if="source.endpoint" class="mui-api-meta">{{ source.endpoint }}</p>
          </div>
          <div class="mui-api-actions">
            <UiButton
              v-if="writable"
              variant="secondary"
              icon="refresh"
              :icon-size="13"
              :disabled="busy || discoveringSource === source.id"
              @click="onSelectModels(source.id)"
            >{{ t(messages.apiSelectModels) }}</UiButton>
            <UiButton
              v-if="source.supportsProbe"
              variant="secondary"
              icon="check"
              :icon-size="13"
              :disabled="busy || probingSource === source.id"
              @click="onProbeSource(source.id)"
            >{{ t(messages.apiProbeEndpoint) }}</UiButton>
            <UiButton
              v-if="source.editable"
              variant="ghost"
              icon="edit"
              :icon-size="13"
              :disabled="busy"
              @click="openEdit(source)"
            >{{ t(messages.edit) }}</UiButton>
            <UiButton
              v-if="source.editable"
              variant="ghost"
              icon="trash"
              :icon-size="13"
              :disabled="busy"
              @click="onDeleteSource(source)"
            >{{ t(messages.apiDelete) }}</UiButton>
          </div>
        </div>

        <p v-if="probesBySource[source.id]" class="mui-api-status mui-api-status-ok">
          <UiIcon name="check" :size="12" />
          <span>{{ formatProbe(probesBySource[source.id]) }}</span>
        </p>

        <ProviderModelList
          :profiles="profilesFor(source.id)"
          :writable="writable"
          :busy="busy"
          :discovering="discoveringSource === source.id"
          :empty-action-visible="true"
          :localize="localize"
          :on-set-default="onSetDefault"
          :on-edit-profile="onEditProfile"
          :on-delete-profile="onDeleteProfile"
          :on-select-models="() => onSelectModels(source.id)"
        />
      </li>
    </ul>
    <p v-else-if="!formOpen" class="mui-api-muted">{{ t(messages.apiNoProviders) }}</p>
  </section>
</template>

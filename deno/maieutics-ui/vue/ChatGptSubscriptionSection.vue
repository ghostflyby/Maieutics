<script setup lang="ts">
import { ref } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import type {
  ChatGptAccount,
  ChatGptLoginStart,
  ProviderProfile,
} from "../../maieutics-frontend/frontendProtocol.ts";
import ProviderModelList from "./ProviderModelList.vue";
import UiButton from "./UiButton.vue";
import UiIcon from "./UiIcon.vue";

const props = defineProps<{
  accounts: readonly ChatGptAccount[];
  activeFlow: ChatGptLoginStart | null;
  profilesBySource: Readonly<Record<string, readonly ProviderProfile[]>>;
  writable: boolean;
  busy: boolean;
  discoveringSource: string | null;
  localize?: ConversationLocalizer;
  onStartLogin: (mode: "pkce" | "device", account?: string) => void;
  onSubmitCallback: (callbackUrl: string) => void;
  onCancelLogin: () => void;
  onLogout: (account: string) => void;
  onSelectModels: (sourceId: string) => void;
  onSetDefault: (profileId: string) => void;
  onEditProfile: (profile: ProviderProfile) => void;
  onDeleteProfile: (profile: ProviderProfile) => void;
  onOpenExternal: (url: string) => void;
  onCopyLink: (url: string) => void;
  onCopyCode: (code: string) => void;
}>();

const t: ConversationLocalizer = (message, ...args) =>
  (props.localize ?? formatConversationMessage)(message, ...args);

const sourceIdForAccount = (account: string): string =>
  account.toLowerCase() === "default" ? "chatgpt" : `chatgpt-${account.toLowerCase()}`;

const profilesForAccount = (account: string): readonly ProviderProfile[] =>
  props.profilesBySource[sourceIdForAccount(account)] ?? [];

const manualCallbackUrl = ref("");
const newAccountLabel = ref("");
const showAddAccount = ref(false);

const submitCallback = () => {
  const url = manualCallbackUrl.value.trim();
  if (!url) return;
  props.onSubmitCallback(url);
  manualCallbackUrl.value = "";
};

const startNamedAccount = (mode: "pkce" | "device") => {
  const account = newAccountLabel.value.trim();
  if (!account) return;
  showAddAccount.value = false;
  newAccountLabel.value = "";
  props.onStartLogin(mode, account);
};
</script>

<template>
  <section class="mui-api-section" :aria-label="t(messages.apiChatGptTitle)">
    <header class="mui-api-section-header">
      <h3>{{ t(messages.apiChatGptTitle) }}</h3>
      <p class="mui-api-muted">{{ t(messages.apiChatGptHint) }}</p>
    </header>

    <div v-if="activeFlow" class="mui-api-surface" role="status">
      <template v-if="activeFlow.mode === 'pkce'">
        <p class="mui-api-strong">{{ t(messages.apiBrowserGuideTitle) }}</p>
        <p class="mui-api-muted">{{ t(messages.apiBrowserGuideHint) }}</p>
        <div class="mui-api-actions">
          <UiButton
            v-if="activeFlow.authorizeUrl"
            variant="primary"
            @click="onOpenExternal(activeFlow.authorizeUrl!)"
          >{{ t(messages.apiOpenBrowserAgain) }}</UiButton>
          <UiButton
            v-if="activeFlow.authorizeUrl"
            variant="secondary"
            icon="copy"
            :icon-size="13"
            @click="onCopyLink(activeFlow.authorizeUrl!)"
          >{{ t(messages.apiCopyLoginLink) }}</UiButton>
          <UiButton
            variant="secondary"
            :disabled="busy"
            @click="onStartLogin('device', activeFlow.account)"
          >{{ t(messages.apiSwitchToDevice) }}</UiButton>
          <UiButton variant="ghost" @click="onCancelLogin()">
            {{ t(messages.apiCancel) }}
          </UiButton>
        </div>
        <details class="mui-api-details">
          <summary>{{ t(messages.apiManualCallbackSummary) }}</summary>
          <p class="mui-api-muted">{{ t(messages.apiManualCallbackHint) }}</p>
          <div class="mui-api-inline">
            <input
              v-model.trim="manualCallbackUrl"
              type="url"
              class="mui-api-input"
              :placeholder="t(messages.apiManualCallbackPlaceholder)"
            />
            <UiButton
              variant="primary"
              :disabled="!manualCallbackUrl || busy"
              @click="submitCallback"
            >{{ t(messages.apiSubmitCallback) }}</UiButton>
          </div>
        </details>
      </template>

      <template v-else>
        <p class="mui-api-strong">{{ t(messages.apiDeviceGuideTitle) }}</p>
        <p class="mui-api-muted">{{ t(messages.apiDeviceGuideHint) }}</p>
        <div class="mui-api-code-row">
          <code class="mui-api-code">{{ activeFlow.userCode }}</code>
          <UiButton
            v-if="activeFlow.userCode"
            variant="secondary"
            icon="copy"
            :icon-size="13"
            @click="onCopyCode(activeFlow.userCode!)"
          >{{ t(messages.apiCopyDeviceCode) }}</UiButton>
        </div>
        <div class="mui-api-actions">
          <UiButton
            v-if="activeFlow.verificationUrl"
            variant="primary"
            @click="onOpenExternal(activeFlow.verificationUrl!)"
          >{{ t(messages.apiOpenVerificationPage) }}</UiButton>
          <UiButton variant="ghost" @click="onCancelLogin()">
            {{ t(messages.apiCancel) }}
          </UiButton>
        </div>
      </template>
      <p class="mui-api-muted">{{ t(messages.apiWaitingAuthorization) }}</p>
    </div>

    <div v-else class="mui-api-actions">
      <UiButton
        variant="primary"
        icon="sparkles"
        :icon-size="14"
        :disabled="busy"
        @click="onStartLogin('pkce')"
      >{{ accounts.length ? t(messages.apiReconnectBrowser) : t(messages.apiSignInBrowser) }}</UiButton>
      <UiButton
        variant="secondary"
        :disabled="busy"
        @click="onStartLogin('device')"
      >{{ t(messages.apiSignInDevice) }}</UiButton>
      <UiButton
        v-if="accounts.length > 0"
        variant="ghost"
        icon="plus"
        :icon-size="13"
        :disabled="busy"
        @click="showAddAccount = !showAddAccount"
      >{{ t(messages.apiAddAccount) }}</UiButton>
    </div>

    <div v-if="showAddAccount && !activeFlow" class="mui-api-inline">
      <input
        v-model.trim="newAccountLabel"
        type="text"
        class="mui-api-input"
        :placeholder="t(messages.apiAccountLabelPlaceholder)"
      />
      <UiButton
        variant="primary"
        :disabled="!newAccountLabel || busy"
        @click="startNamedAccount('pkce')"
      >{{ t(messages.apiSignInBrowser) }}</UiButton>
      <UiButton
        variant="secondary"
        :disabled="!newAccountLabel || busy"
        @click="startNamedAccount('device')"
      >{{ t(messages.apiSignInDevice) }}</UiButton>
    </div>

    <ul v-if="accounts.length" class="mui-api-list">
      <li v-for="account in accounts" :key="account.account" class="mui-api-row mui-api-row-stack">
        <div class="mui-api-row-line">
          <div class="mui-api-row-info">
            <div class="mui-api-row-title">
              <strong>{{ account.email || account.account }}</strong>
              <span class="mui-api-tag">{{ account.account }}</span>
              <span v-if="account.planType" class="mui-api-tag mui-api-tag-accent">
                {{ account.planType }}
              </span>
              <span v-if="account.needsReauth" class="mui-api-status mui-api-status-error">
                <UiIcon name="alert" :size="12" />
                {{ t(messages.apiReauthRequired) }}
              </span>
              <span v-else-if="account.signedIn" class="mui-api-status mui-api-status-ok">
                <UiIcon name="check" :size="12" />
                {{ t(messages.apiSignedIn) }}
              </span>
            </div>
            <p v-if="account.accountId" class="mui-api-meta">
              {{ t(messages.apiWorkspaceId, account.accountId) }}
            </p>
          </div>
          <div class="mui-api-actions">
            <UiButton
              variant="secondary"
              icon="refresh"
              :icon-size="13"
              :disabled="busy || discoveringSource === sourceIdForAccount(account.account)"
              @click="onSelectModels(sourceIdForAccount(account.account))"
            >{{ t(messages.apiSelectModels) }}</UiButton>
            <UiButton
              v-if="account.needsReauth"
              variant="primary"
              :disabled="busy"
              @click="onStartLogin('pkce', account.account)"
            >{{ t(messages.apiSignInAgain) }}</UiButton>
            <UiButton
              variant="ghost"
              :disabled="busy"
              @click="onLogout(account.account)"
            >{{ t(messages.apiSignOut) }}</UiButton>
          </div>
        </div>

        <ProviderModelList
          :profiles="profilesForAccount(account.account)"
          :writable="writable"
          :busy="busy"
          :discovering="discoveringSource === sourceIdForAccount(account.account)"
          :empty-action-visible="true"
          :localize="localize"
          :on-set-default="onSetDefault"
          :on-edit-profile="onEditProfile"
          :on-delete-profile="onDeleteProfile"
          :on-select-models="() => onSelectModels(sourceIdForAccount(account.account))"
        />
      </li>
    </ul>
    <p v-else-if="!activeFlow" class="mui-api-muted">{{ t(messages.apiNoChatGptAccounts) }}</p>
  </section>
</template>

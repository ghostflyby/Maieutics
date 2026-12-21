<script setup lang="ts">
import { ref } from "vue";
import type { ChatGptAuthModel } from "../contracts.ts";
import { defaultLocalizer, formatMessage, type Localizer } from "../localize.ts";

const props = defineProps<{
  localize?: Localizer;
  model: ChatGptAuthModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
const callbackUrl = ref("");
const copiedNotice = ref("");

const backendLabel = (backend?: string) => {
  switch (backend) {
    case "macos-keychain":
      return t("secretBackendMacOsKeychain");
    case "windows-dpapi":
      return t("secretBackendWindowsDpapi");
    case "linux-secret-service":
      return t("secretBackendLinuxSecretService");
    case "restricted-file":
      return t("secretBackendRestrictedFile");
    default:
      return backend || "—";
  }
};

const copyText = async (
  value: string | null | undefined,
  labelKey: "copiedLoginLink" | "copiedDeviceCode",
) => {
  if (!value) return;
  try {
    await navigator.clipboard.writeText(value);
    copiedNotice.value = t(labelKey);
  } catch {
    copiedNotice.value = "";
  }
};

const submitCallback = () => {
  const value = callbackUrl.value.trim();
  if (!value || !props.model.activeFlow) return;
  props.model.onSubmitCallback(props.model.activeFlow.flowId, value);
  callbackUrl.value = "";
};
</script>

<template>
  <section class="mweb-settings mweb-chatgpt-auth" :aria-label="t('chatGptSubscription')">
    <h2>{{ t("chatGptSubscription") }}</h2>
    <p class="mweb-muted">{{ t("chatGptSubscriptionHint") }}</p>
    <p v-if="model.storageBackend" class="mweb-muted">
      {{ t("secretStorageBackend", backendLabel(model.storageBackend)) }}
    </p>

    <ul v-if="model.accounts.length" class="mweb-chatgpt-accounts">
      <li v-for="account in model.accounts" :key="account.account" class="mweb-chatgpt-account-row">
        <div>
          <strong>{{ account.email || account.account }}</strong>
          <span v-if="account.planType" class="mweb-chatgpt-badge">{{ account.planType }}</span>
          <span v-if="account.needsReauth"
            class="mweb-error">{{ t("chatGptReauthRequired") }}</span>
          <span v-else-if="account.signedIn" class="mweb-muted">{{ t("chatGptSignedIn") }}</span>
          <div v-if="account.accountId" class="mweb-muted">
            {{ t("chatGptWorkspaceId", account.accountId) }}
          </div>
        </div>
        <div class="mweb-model-source-actions">
          <button
            v-if="account.needsReauth"
            type="button"
            class="mweb-primary"
            :disabled="model.disabled || model.busy"
            @click="model.onStartLogin('pkce', account.account)"
          >
            {{ t("chatGptSignInAgain") }}
          </button>
          <button
            type="button"
            :disabled="model.disabled || model.busy"
            @click="model.onLogout(account.account)"
          >
            {{ t("chatGptSignOut") }}
          </button>
        </div>
      </li>
    </ul>

    <div v-if="!model.activeFlow" class="mweb-model-source-actions">
      <button
        type="button"
        class="mweb-primary"
        :disabled="model.disabled || model.busy"
        @click="model.onStartLogin('pkce')"
      >
        {{ model.accounts.length ? t("chatGptReconnectBrowser") : t("chatGptSignInBrowser") }}
      </button>
      <button
        type="button"
        :disabled="model.disabled || model.busy"
        @click="model.onStartLogin('device')"
      >
        {{ t("chatGptSignInDevice") }}
      </button>
      <button
        type="button"
        class="mweb-ghost"
        :disabled="model.disabled || model.busy"
        @click="model.onRefresh()"
      >
        {{ t("refresh") }}
      </button>
    </div>

    <div v-else class="mweb-chatgpt-flow" role="status">
      <template v-if="model.activeFlow.mode === 'pkce'">
        <p><strong>{{ t("chatGptBrowserGuideTitle") }}</strong></p>
        <ol class="mweb-chatgpt-steps">
          <li>{{ t("chatGptBrowserStepOpen") }}</li>
          <li>{{ t("chatGptBrowserStepApprove") }}</li>
          <li>{{ t("chatGptBrowserStepReturn") }}</li>
        </ol>
        <div class="mweb-model-source-actions">
          <a
            v-if="model.activeFlow.authorizeUrl"
            :href="model.activeFlow.authorizeUrl"
            target="_blank"
            rel="noopener noreferrer"
            class="mweb-primary mweb-link-button"
          >
            {{ t("chatGptOpenBrowserLink") }}
          </a>
          <button
            type="button"
            @click="void copyText(model.activeFlow.authorizeUrl, 'copiedLoginLink')"
          >
            {{ t("chatGptCopyLoginLink") }}
          </button>
          <button
            type="button"
            @click="model.onStartLogin('device', model.activeFlow.account)"
          >
            {{ t("chatGptSwitchToDevice") }}
          </button>
          <button
            type="button"
            class="mweb-ghost"
            @click="model.onCancelLogin(model.activeFlow.flowId)"
          >
            {{ t("cancel") }}
          </button>
        </div>

        <details class="mweb-chatgpt-manual">
          <summary>{{ t("chatGptManualCallbackSummary") }}</summary>
          <p class="mweb-muted">{{ t("chatGptManualCallbackHint") }}</p>
          <div class="mweb-model-source-actions">
            <input
              v-model.trim="callbackUrl"
              type="url"
              :placeholder="t('chatGptManualCallbackPlaceholder')"
            />
            <button
              type="button"
              class="mweb-primary"
              :disabled="!callbackUrl || model.busy"
              @click="submitCallback"
            >
              {{ t("chatGptSubmitCallback") }}
            </button>
          </div>
        </details>
      </template>

      <template v-else>
        <p><strong>{{ t("chatGptDeviceGuideTitle") }}</strong></p>
        <ol class="mweb-chatgpt-steps">
          <li>{{ t("chatGptDeviceStepOpen") }}</li>
          <li>{{ t("chatGptDeviceStepEnterCode") }}</li>
        </ol>
        <p class="mweb-chatgpt-code-box">
          <code>{{ model.activeFlow.userCode }}</code>
          <button
            type="button"
            @click="void copyText(model.activeFlow.userCode, 'copiedDeviceCode')"
          >
            {{ t("chatGptCopyDeviceCode") }}
          </button>
        </p>
        <div class="mweb-model-source-actions">
          <a
            v-if="model.activeFlow.verificationUrl"
            :href="model.activeFlow.verificationUrl"
            target="_blank"
            rel="noopener noreferrer"
            class="mweb-primary mweb-link-button"
          >
            {{ t("chatGptOpenVerificationPage") }}
          </a>
          <button
            type="button"
            class="mweb-ghost"
            @click="model.onCancelLogin(model.activeFlow.flowId)"
          >
            {{ t("cancel") }}
          </button>
        </div>
      </template>
      <p class="mweb-muted">{{ t("chatGptWaitingAuthorization") }}</p>
    </div>

    <p v-if="copiedNotice" role="status" class="mweb-muted">{{ copiedNotice }}</p>
    <p v-if="model.notice" role="status" class="mweb-muted">{{ formatMessage(t, model.notice) }}</p>
    <p v-if="model.error" role="alert" class="mweb-error">{{ formatMessage(t, model.error) }}</p>
  </section>
</template>

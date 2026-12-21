<script setup lang="ts">
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import type { ProviderProfile } from "../../maieutics-frontend/frontendProtocol.ts";
import UiButton from "./UiButton.vue";
import UiIcon from "./UiIcon.vue";

const props = defineProps<{
  profiles: readonly ProviderProfile[];
  writable: boolean;
  busy: boolean;
  discovering?: boolean;
  emptyActionVisible?: boolean;
  localize?: ConversationLocalizer;
  onSetDefault: (profileId: string) => void;
  onEditProfile: (profile: ProviderProfile) => void;
  onDeleteProfile: (profile: ProviderProfile) => void;
  onSelectModels?: () => void;
}>();

const t: ConversationLocalizer = (message, ...args) =>
  (props.localize ?? formatConversationMessage)(message, ...args);

const formatContextWindow = (tokens: number): string =>
  tokens >= 1000 ? `${Math.round(tokens / 1000)}K` : String(tokens);
</script>

<template>
  <div class="mui-api-submodels">
    <ul v-if="profiles.length > 0" class="mui-api-sublist">
      <li v-for="profile in profiles" :key="profile.id" class="mui-api-subrow">
        <div class="mui-api-row-info">
          <div class="mui-api-row-title">
            <code>{{ profile.model }}</code>
            <span
              v-if="profile.id.toLowerCase() !== profile.model.toLowerCase()"
              class="mui-api-tag"
            >{{ profile.id }}</span>
            <span v-if="profile.isDefault" class="mui-api-status mui-api-status-ok">
              <UiIcon name="check" :size="12" />
              {{ t(messages.apiDefaultBadge) }}
            </span>
            <span v-if="profile.synthetic" class="mui-api-tag">
              {{ t(messages.apiSyntheticBadge) }}
            </span>
            <span v-if="profile.reasoningEffort" class="mui-api-tag">
              {{ profile.reasoningEffort }}
            </span>
            <span v-if="profile.maxOutputTokens" class="mui-api-tag">
              max {{ profile.maxOutputTokens }}
            </span>
            <span v-if="profile.contextWindow" class="mui-api-tag">
              {{ formatContextWindow(profile.contextWindow) }}
            </span>
          </div>
        </div>
        <div class="mui-api-actions">
          <UiButton
            v-if="writable && !profile.isDefault"
            variant="ghost"
            icon="check"
            :icon-size="13"
            :disabled="busy"
            @click="onSetDefault(profile.id)"
          >{{ t(messages.apiSetDefault) }}</UiButton>
          <UiButton
            v-if="profile.editable && writable"
            variant="ghost"
            icon="edit"
            :icon-size="13"
            :disabled="busy"
            @click="onEditProfile(profile)"
          >{{ t(messages.edit) }}</UiButton>
          <UiButton
            v-if="profile.editable && writable"
            variant="ghost"
            icon="trash"
            :icon-size="13"
            :disabled="busy"
            @click="onDeleteProfile(profile)"
          >{{ t(messages.apiDelete) }}</UiButton>
        </div>
      </li>
    </ul>
    <div v-else class="mui-api-subempty">
      <span class="mui-api-muted">{{ t(messages.apiNoModelsForProvider) }}</span>
      <UiButton
        v-if="emptyActionVisible && writable && onSelectModels"
        variant="secondary"
        icon="plus"
        :icon-size="13"
        :disabled="busy || discovering"
        @click="onSelectModels()"
      >{{ t(messages.apiSelectModels) }}</UiButton>
    </div>
  </div>
</template>

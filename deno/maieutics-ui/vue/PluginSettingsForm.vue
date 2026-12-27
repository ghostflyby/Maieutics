<script setup lang="ts">
import { computed, ref, watch } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import {
  type PluginSettingsDraft,
  pluginSettingsDraft,
  type PluginSettingsSchema,
  type PluginSettingsValues,
  preparePluginSettingsPayload,
  schemaProperties,
  schemaRequired,
} from "../core/pluginSettings.ts";
import PluginSettingsField from "./PluginSettingsField.vue";

const props = withDefaults(
  defineProps<{
    schema: PluginSettingsSchema;
    settings?: PluginSettingsValues;
    busy?: boolean;
    localize?: ConversationLocalizer;
    onSubmit: (settings: PluginSettingsValues) => Promise<void> | void;
  }>(),
  {
    busy: false,
  },
);

const localize: ConversationLocalizer = (template, ...values) =>
  (props.localize ?? formatConversationMessage)(template, ...values);

const draft = ref<PluginSettingsDraft>(pluginSettingsDraft(props.schema, props.settings));
const properties = computed(() => schemaProperties(props.schema));
const error = ref("");
const submitting = ref(false);

watch(
  () => [props.schema, props.settings] as const,
  ([schema, settings]) => {
    draft.value = pluginSettingsDraft(schema, settings);
  },
);

const translateError = (key: string, args: readonly (string | number)[] = []) => {
  const messagesByKey = messages as Record<string, string>;
  const template = messagesByKey[key] ?? messages.pluginSettingInvalid;
  return localize(template, ...args);
};

const submit = async () => {
  if (props.busy || submitting.value) return;
  error.value = "";
  const { payload, errors } = preparePluginSettingsPayload(props.schema, draft.value);
  if (errors.length > 0) {
    const first = errors[0];
    error.value = translateError(first.key, first.args);
    return;
  }
  submitting.value = true;
  try {
    await props.onSubmit(payload);
  } catch (failure) {
    error.value = failure instanceof Error && failure.message
      ? failure.message
      : localize(messages.pluginSettingSaveFailed);
  } finally {
    submitting.value = false;
  }
};
</script>

<template>
  <form class="mui-plugin-settings" @submit.prevent="submit">
    <p v-if="error" role="alert" class="mui-error">{{ error }}</p>
    <PluginSettingsField
      v-for="[name, node] in properties"
      :key="name"
      :name="name"
      :schema="node"
      :model-value="draft[name]"
      :required="schemaRequired(schema, name)"
      :path="name"
      :localize="localize"
      @update:model-value="draft = { ...draft, [name]: $event }"
    />
    <div class="mui-settings-actions">
      <button
        type="submit"
        class="mui-button mui-primary"
        :disabled="busy || submitting"
      >{{ localize(messages.pluginSettingSave) }}</button>
    </div>
  </form>
</template>

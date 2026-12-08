<script setup lang="ts">
import { computed, nextTick, onMounted, ref, shallowRef } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import type {
  InputContext,
  PromptChoice,
  SkillChoice,
} from "../../maieutics-frontend/frontendInput.ts";
import UiIcon from "./UiIcon.vue";

const props = defineProps<{
  localize?: ConversationLocalizer;
  skills: readonly SkillChoice[];
  prompts: readonly PromptChoice[];
  initialPrompt?: PromptChoice;
  onSelect: (context: InputContext) => void;
  onFile: () => void;
  onClose: () => void;
}>();

const localize: ConversationLocalizer = (template, ...values) =>
  (props.localize ?? formatConversationMessage)(template, ...values);

const query = ref("");
const prompt = shallowRef<PromptChoice | undefined>(props.initialPrompt);
const arguments_ = ref<Record<string, string>>({});
const notice = ref("");
const dialog = ref<HTMLElement>();

const focusFirst = () => {
  void nextTick(() => {
    (dialog.value?.querySelector<HTMLElement>("input") ??
      dialog.value?.querySelector<HTMLElement>("button"))?.focus();
  });
};

onMounted(focusFirst);

const select = (context: InputContext) => {
  try {
    props.onSelect(context);
    notice.value = "";
  } catch {
    notice.value = localize(messages.contextSelectionFailed);
  }
};

const matchingSkills = computed(() => {
  const needle = query.value.toLowerCase();
  return props.skills.filter((item) =>
    `${item.name} ${item.description}`.toLowerCase().includes(needle)
  );
});

const matchingPrompts = computed(() => {
  const needle = query.value.toLowerCase();
  return props.prompts.filter((item) =>
    item.referencable &&
    `${item.serverId} ${item.name} ${item.description ?? ""}`.toLowerCase().includes(needle)
  );
});

const onKeydown = (event: KeyboardEvent) => {
  if (event.key !== "Escape") return;
  event.preventDefault();
  if (prompt.value) {
    prompt.value = undefined;
    notice.value = "";
    focusFirst();
  } else {
    props.onClose();
  }
};

const submitPrompt = () => {
  if (!prompt.value) return;
  select({
    kind: "prompt",
    serverId: prompt.value.serverId,
    name: prompt.value.name,
    arguments: { ...arguments_.value },
  });
};

const openPrompt = (item: PromptChoice) => {
  prompt.value = item;
  arguments_.value = {};
  notice.value = "";
  focusFirst();
};

const backToList = () => {
  prompt.value = undefined;
  notice.value = "";
  focusFirst();
};
</script>

<template>
  <section
    ref="dialog"
    class="mui-context-picker"
    role="dialog"
    :aria-label="localize(messages.addContext)"
    @keydown="onKeydown"
  >
    <header class="mui-picker-header">
      <h2>{{ prompt ? prompt.name : localize(messages.addContext) }}</h2>
      <button
        type="button"
        class="mui-button mui-picker-close"
        @click="onClose"
      ><UiIcon name="close" :size="14" />{{ localize(messages.closeContext) }}</button>
    </header>
    <p v-if="notice" role="alert" class="mui-error">{{ notice }}</p>
    <form v-if="prompt" class="mui-picker-form" @submit.prevent="submitPrompt">
      <label v-for="argument in prompt.arguments" :key="argument.name">
        {{ argument.name }}{{ argument.required ? " *" : "" }}
        <small v-if="argument.description">{{ argument.description }}</small>
        <input
          :required="argument.required"
          :value="arguments_[argument.name] ?? ''"
          maxlength="16000"
          @input="arguments_[argument.name] = ($event.target as HTMLInputElement).value"
        >
      </label>
      <footer class="mui-picker-actions">
        <button
          type="submit"
          class="mui-button mui-picker-primary"
        >{{ localize(messages.addPrompt) }}</button>
        <button
          type="button"
          class="mui-button"
          @click="backToList"
        >{{ localize(messages.backContext) }}</button>
      </footer>
    </form>
    <template v-else>
      <label class="mui-picker-search">
        {{ localize(messages.searchContext) }}
        <input
          v-model="query"
          type="search"
          :placeholder="localize(messages.searchContext)"
        >
      </label>
      <button
        type="button"
        class="mui-button mui-picker-file"
        @click="onFile"
      ><UiIcon name="file" :size="14" />{{ localize(messages.selectFile) }}</button>
      <h3 class="mui-picker-group">{{ localize(messages.skillsList) }}</h3>
      <ul v-if="matchingSkills.length" :aria-label="localize(messages.skillsList)">
        <li v-for="item in matchingSkills" :key="`skill:${item.name}`">
          <button
            type="button"
            class="mui-picker-item"
            @click="select({ kind: 'skill', name: item.name })"
          >{{ item.name }}<small v-if="item.description">{{ item.description }}</small></button>
        </li>
      </ul>
      <p v-else class="mui-picker-empty">{{ localize(messages.emptySkills) }}</p>
      <h3 class="mui-picker-group">{{ localize(messages.promptsList) }}</h3>
      <ul v-if="matchingPrompts.length" :aria-label="localize(messages.promptsList)">
        <li v-for="item in matchingPrompts" :key="`prompt:${item.serverId}:${item.name}`">
          <button
            type="button"
            class="mui-picker-item"
            @click="openPrompt(item)"
          >{{ item.serverId }} / {{ item.name }}</button>
        </li>
      </ul>
      <p v-else class="mui-picker-empty">{{ localize(messages.emptyPrompts) }}</p>
    </template>
  </section>
</template>

<script setup lang="ts">
import { computed, nextTick, onScopeDispose, ref, shallowRef } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import type { ConversationViewState } from "../core/runtime.ts";
import type { ComposerActions, ConversationSubmission } from "./contracts.ts";
import {
  type CommandCompletion,
  MaximumInputCharacters,
} from "../../maieutics-frontend/frontendInput.ts";
import UiIcon from "./UiIcon.vue";

const props = withDefaults(
  defineProps<{
    actions?: ComposerActions;
    disabled?: boolean;
    submitLabel?: string;
    view: ConversationViewState;
    localize?: ConversationLocalizer;
  }>(),
  {
    disabled: false,
  },
);

const localize: ConversationLocalizer = (template, ...values) =>
  (props.localize ?? formatConversationMessage)(template, ...values);

const emit = defineEmits<{
  submit: [submission: ConversationSubmission];
}>();

const shortcut = /Mac|iPhone|iPad/.test(navigator.platform) ? "⌘Enter" : "Ctrl+Enter";
const draft = ref(props.view.draft);
const items = shallowRef(props.view.input.items);
const editor = ref<HTMLTextAreaElement>();
const suggestions = shallowRef<CommandCompletion>();
const notice = ref("");
const closed = ref(props.view.signal.aborted);

let completion: AbortController | undefined;
let completionRevision = -1;
let completionCaret = -1;
let observedRevision = props.view.input.revision;

const invalidate = () => {
  completion?.abort();
  suggestions.value = undefined;
};

const showError = (error: unknown) => {
  notice.value = error && typeof error === "object" && "code" in error &&
      error.code === "input_capacity"
    ? localize(messages.inputCapacity, MaximumInputCharacters)
    : localize(messages.invalidSubmission);
};

const complete = () => {
  invalidate();
  const element = editor.value;
  if (
    !element || !props.actions?.complete ||
    element.selectionStart !== element.selectionEnd || !/^\s*[%/]/.test(props.view.draft)
  ) return;
  completion = new AbortController();
  const signal = AbortSignal.any([completion.signal, props.view.signal]);
  const revision = props.view.input.revision;
  const caret = element.selectionStart;
  void props.actions.complete(props.view.draft, caret, signal).then((answer) => {
    if (
      signal.aborted || props.view.input.revision !== revision ||
      editor.value?.selectionStart !== caret ||
      editor.value.selectionEnd !== caret
    ) return;
    if (
      answer.tokenStart < 0 || answer.tokenEnd < answer.tokenStart ||
      answer.tokenEnd > props.view.draft.length || answer.matches.length > 128
    ) return;
    completionRevision = revision;
    completionCaret = caret;
    suggestions.value = answer;
  }).catch((error) => {
    if (!signal.aborted) notice.value = String(error);
  });
};

const chooseCompletion = (text: string) => {
  const answer = suggestions.value;
  const element = editor.value;
  if (
    !answer || !element || completionRevision !== props.view.input.revision ||
    element.selectionStart !== completionCaret
  ) return;
  const value = props.view.draft.slice(0, answer.tokenStart) + text +
    props.view.draft.slice(answer.tokenEnd);
  invalidate();
  try {
    props.view.setDraft(value);
    notice.value = "";
  } catch (error) {
    showError(error);
    return;
  }
  void nextTick(() => {
    element.focus();
    element.setSelectionRange(
      answer.tokenStart + text.length,
      answer.tokenStart + text.length,
    );
  });
};

const stop = closed.value ? () => {} : props.view.subscribe(() => {
  draft.value = props.view.draft;
  items.value = props.view.input.items;
  if (observedRevision !== props.view.input.revision) {
    observedRevision = props.view.input.revision;
    invalidate();
  }
});

const close = () => {
  closed.value = true;
  draft.value = "";
  items.value = [];
  invalidate();
};

props.view.signal.addEventListener("abort", close, { once: true });
onScopeDispose(() => {
  invalidate();
  props.view.signal.removeEventListener("abort", close);
  stop();
});

const submitDisabled = computed(() =>
  closed.value || props.disabled || (!draft.value.trim() && !items.value.length) ||
  items.value.some((item) => item.state !== "ready")
);

const onSubmit = () => {
  if (props.view.signal.aborted || props.disabled) return;
  if (props.view.input.empty || !props.view.input.ready) return;
  try {
    const submission = props.view.captureSubmission();
    notice.value = "";
    if (!props.view.input.empty && props.view.input.ready) emit("submit", submission);
  } catch (error) {
    showError(error);
  }
};

const onEditorKeydown = (event: KeyboardEvent) => {
  if (event.key === "Escape" && suggestions.value?.matches.length) {
    event.preventDefault();
    invalidate();
    return;
  }
  if (
    (event.key === "ArrowDown" || event.key === "ArrowUp") &&
    suggestions.value?.matches.length
  ) {
    const buttons = event.currentTarget instanceof HTMLTextAreaElement
      ? Array.from(
        event.currentTarget.form?.querySelectorAll<HTMLButtonElement>(".mui-completions button") ??
          [],
      )
      : [];
    if (buttons.length) {
      event.preventDefault();
      buttons[event.key === "ArrowDown" ? 0 : buttons.length - 1]?.focus();
      return;
    }
  }
  if (
    event.key === "Enter" && (event.metaKey || event.ctrlKey) &&
    // WebKit can emit compositionend before the IME-confirming Enter.
    !event.isComposing && event.keyCode !== 229 && !props.view.signal.aborted &&
    !props.disabled &&
    event.currentTarget instanceof HTMLTextAreaElement
  ) {
    event.preventDefault();
    event.currentTarget.form?.requestSubmit();
  }
};

const onEditorInput = (event: Event) => {
  if (!props.view.signal.aborted && event.target instanceof HTMLTextAreaElement) {
    props.view.setDraft(event.target.value);
    if (!("isComposing" in event && event.isComposing)) complete();
  }
};

const onEditorKeyup = (event: KeyboardEvent) => {
  if (["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) complete();
};

const onCompletionsKeydown = (event: KeyboardEvent) => {
  if (event.key === "Escape") {
    event.preventDefault();
    invalidate();
    editor.value?.focus();
    return;
  }
  if (event.key !== "ArrowDown" && event.key !== "ArrowUp") return;
  const list = event.currentTarget as HTMLElement;
  const buttons = Array.from(list.querySelectorAll<HTMLButtonElement>("button"));
  const index = buttons.indexOf(event.target as HTMLButtonElement);
  if (index < 0 || !buttons.length) return;
  event.preventDefault();
  const next = (index + (event.key === "ArrowDown" ? 1 : -1) + buttons.length) % buttons.length;
  buttons[next]?.focus();
};

const onPickContext = () => {
  void props.actions?.pickContext?.().then(() => editor.value?.focus()).catch((error) =>
    notice.value = String(error)
  );
};
</script>

<template>
  <form
    class="mui-composer"
    :data-composer-view-id="view.id"
    :aria-label="localize(messages.composer)"
    @submit.prevent="onSubmit"
  >
    <ul
      v-if="suggestions?.matches.length"
      class="mui-completions"
      :aria-label="localize(messages.completions)"
      @keydown="onCompletionsKeydown"
    >
      <li v-for="text in suggestions.matches" :key="text">
        <button type="button" @mousedown.prevent @click="chooseCompletion(text)">{{ text }}</button>
      </li>
    </ul>
    <ul class="mui-context" :aria-label="localize(messages.selectedContext)">
      <li v-for="item in items" :key="item.id" :data-context-state="item.state">
        <span>{{ item.label }}</span>
        <span v-if="item.state === 'pending'"
          role="status">{{ localize(messages.uploading) }}</span>
        <span v-if="item.error" role="alert">{{ item.error }}</span>
        <button
          type="button"
          :disabled="closed || disabled"
          :aria-label="localize(messages.removeContext, item.label)"
          @click="view.input.remove(item.id)"
        >×</button>
      </li>
    </ul>
    <textarea
      ref="editor"
      class="mui-editor"
      :value="draft"
      :disabled="closed"
      maxlength="64000"
      :placeholder="localize(messages.placeholder)"
      :aria-label="localize(messages.messageInput)"
      @keydown="onEditorKeydown"
      @input="onEditorInput"
      @click="complete"
      @select="complete"
      @keyup="onEditorKeyup"
    />
    <p v-if="notice" role="status" class="mui-composer-notice">{{ notice }}</p>
    <button
      v-if="actions?.pickContext"
      type="button"
      class="mui-button mui-add-context"
      :disabled="closed || disabled"
      @click="onPickContext"
    ><UiIcon name="paperclip" :size="14" />{{ localize(messages.addContext) }}</button>
    <slot name="leading-actions" />
    <small class="mui-composer-hint">{{ localize(messages.sendShortcut, shortcut) }}</small>
    <slot name="trailing-actions" />
    <button
      class="mui-button mui-submit"
      type="submit"
      :disabled="submitDisabled"
    ><UiIcon name="send" :size="14" />{{ submitLabel ?? localize(messages.send) }}</button>
  </form>
</template>

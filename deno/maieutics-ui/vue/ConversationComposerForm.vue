<script setup lang="ts">
import { computed, nextTick, onScopeDispose, ref, shallowRef, watch } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import type { ConversationViewState } from "../core/runtime.ts";
import type { ComposerActions, ConversationSubmission } from "./contracts.ts";
import { MaximumInputCharacters } from "../../maieutics-frontend/frontendInput.ts";
import {
  type ComposerContextCatalog,
  type ComposerSuggestion,
  detectCompletionTrigger,
  formatPromptTemplateInvocation,
  matchContextSuggestions,
  matchTemplateSuggestions,
  mergeCompletionSuggestions,
  stripTriggerToken,
} from "../core/completion.ts";
import type { PromptTemplateInfo } from "../../maieutics-frontend/frontendProtocol.ts";
import PluginViews from "./PluginViews.vue";
import UiIcon from "./UiIcon.vue";

const props = withDefaults(
  defineProps<{
    actions?: ComposerActions;
    disabled?: boolean;
    hostShortcuts?: boolean;
    submitLabel?: string;
    view: ConversationViewState;
    localize?: ConversationLocalizer;
  }>(),
  {
    disabled: false,
    hostShortcuts: false,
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
const form = ref<HTMLFormElement>();
const previewHost = ref<HTMLElement>();
const suggestions = shallowRef<readonly ComposerSuggestion[]>([]);
const previewing = ref(false);
const dragDepth = ref(0);
const dragging = computed(() => dragDepth.value > 0);
const pendingPrompts = ref(0);
const notice = ref("");
const templatePicker = ref<{
  template: PromptTemplateInfo;
  tokenStart: number;
  tokenEnd: number;
  originalDraft: string;
}>();
const templatePickerHost = ref<HTMLElement>();
const templateArguments = ref<Record<string, string>>({});
const closed = ref(props.view.signal.aborted);
const composerFocused = ref(false);
const composing = ref(false);

let completion: AbortController | undefined;
let previewAbort: AbortController | undefined;
let compositionFrame: number | undefined;
let completionRevision = -1;
let completionCaret = -1;
let observedRevision = props.view.input.revision;
let cachedCatalog: ComposerContextCatalog | undefined;
let catalogFetchedAt = 0;
const catalogTtlMs = 30_000;

const invalidate = () => {
  completion?.abort();
  suggestions.value = [];
};

const showError = (error: unknown) => {
  if (error && typeof error === "object" && "code" in error && error.code === "input_capacity") {
    notice.value = localize(messages.inputCapacity, MaximumInputCharacters);
    return;
  }
  notice.value = error instanceof Error && error.message
    ? error.message
    : localize(messages.invalidSubmission);
};

const templateMissingRequired = computed(() =>
  templatePicker.value?.template.arguments.find((argument) =>
    argument.required &&
    (templateArguments.value[argument.name] ?? argument.default ?? "").length === 0
  )
);

const insertTemplateInvocation = (
  template: PromptTemplateInfo,
  tokenStart: number,
  tokenEnd: number,
  originalDraft: string,
  arguments_: Readonly<Record<string, string>>,
) => {
  const before = originalDraft.slice(0, tokenStart);
  const after = originalDraft.slice(tokenEnd);
  const invocation = formatPromptTemplateInvocation(template, arguments_);
  const value = `${before}${invocation}${after.length > 0 ? after : " "}`;
  try {
    props.view.setDraft(value);
    notice.value = "";
  } catch (error) {
    showError(error);
    return;
  }
  templatePicker.value = undefined;
  templateArguments.value = {};
  const nextCaret = value.length;
  const settledRevision = props.view.input.revision;
  void nextTick(() => {
    const element = editor.value;
    element?.focus();
    if (element && props.view.input.revision === settledRevision) {
      element.setSelectionRange(nextCaret, nextCaret);
    }
  });
};

const confirmTemplate = () => {
  const picker = templatePicker.value;
  if (!picker || closed.value || templateMissingRequired.value) return;
  insertTemplateInvocation(
    picker.template,
    picker.tokenStart,
    picker.tokenEnd,
    picker.originalDraft,
    templateArguments.value,
  );
};

const cancelTemplate = () => {
  templatePicker.value = undefined;
  templateArguments.value = {};
  void nextTick(() => editor.value?.focus());
};

const closeTemplatePicker = () => {
  templatePicker.value = undefined;
  templateArguments.value = {};
};

const onTemplateArgumentKeydown = (event: KeyboardEvent) => {
  if (event.key !== "Enter") return;
  if (event.isComposing || event.keyCode === 229) return;
  event.preventDefault();
  confirmTemplate();
};

const onFocusIn = () => {
  composerFocused.value = true;
};

const onFocusOut = (event: FocusEvent) => {
  const current = event.currentTarget;
  if (!(current instanceof HTMLElement) || !current.contains(event.relatedTarget as Node | null)) {
    composerFocused.value = false;
  }
};

const onWindowBlur = () => {
  composerFocused.value = false;
};

const onWindowFocus = () => {
  composerFocused.value = Boolean(
    form.value && document.activeElement && form.value.contains(document.activeElement),
  );
};

window.addEventListener("blur", onWindowBlur);
window.addEventListener("focus", onWindowFocus);

const onCompositionStart = () => {
  composing.value = true;
  if (compositionFrame !== undefined) cancelAnimationFrame(compositionFrame);
  compositionFrame = undefined;
};

const onCompositionEnd = () => {
  // The confirming Enter can follow compositionend before the next frame.
  compositionFrame = requestAnimationFrame(() => {
    composing.value = false;
    compositionFrame = undefined;
  });
};

const readCatalog = async (signal: AbortSignal): Promise<ComposerContextCatalog | undefined> => {
  const loader = props.actions?.loadContextCatalog;
  if (!loader) return undefined;
  const now = Date.now();
  if (cachedCatalog && now - catalogFetchedAt < catalogTtlMs) return cachedCatalog;
  const loaded = await loader(signal);
  if (!signal.aborted) {
    cachedCatalog = loaded;
    catalogFetchedAt = Date.now();
  }
  return loaded;
};

const complete = () => {
  invalidate();
  const element = editor.value;
  if (!element || element.selectionStart !== element.selectionEnd) return;
  const caret = element.selectionStart;
  const trigger = detectCompletionTrigger(props.view.draft, caret);
  if (!trigger) return;
  const completeFn = props.actions?.complete;
  const mention = trigger.kind === "context" && trigger.leader === "@";
  const wantCommand = (trigger.kind === "command" || mention) && Boolean(completeFn);
  const wantContext = Boolean(props.actions?.loadContextCatalog) &&
    (trigger.kind === "context" || (trigger.kind === "command" && trigger.includeContext));
  if (!wantCommand && !wantContext) return;

  completion = new AbortController();
  const signal = AbortSignal.any([completion.signal, props.view.signal]);
  const revision = props.view.input.revision;
  const currentDraft = props.view.draft;

  const commandTask = wantCommand && completeFn
    ? mention
      ? completeFn("@" + trigger.query, trigger.query.length + 1, signal)
        .then((answer) => ({
          ...answer,
          tokenStart: trigger.tokenStart,
          tokenEnd: trigger.tokenEnd,
        }))
        .catch(() => undefined)
      : completeFn(currentDraft, caret, signal)
    : Promise.resolve(undefined);
  const catalogTask = wantContext
    ? readCatalog(signal).catch(() => undefined)
    : Promise.resolve(undefined);

  void Promise.all([commandTask, catalogTask]).then(([commandAnswer, catalog]) => {
    if (
      signal.aborted || props.view.input.revision !== revision ||
      editor.value?.selectionStart !== caret ||
      editor.value.selectionEnd !== caret
    ) return;
    const contextMatches = catalog
      ? matchContextSuggestions(
        catalog,
        trigger.query,
        trigger.tokenStart,
        trigger.tokenEnd,
        currentDraft.slice(caret),
      )
      : [];
    const templateEnd = caret +
      (/^[A-Za-z0-9_:-]*/.exec(currentDraft.slice(caret))?.[0].length ?? 0);
    const trailing = currentDraft.slice(templateEnd);
    const commandMatches = commandAnswer?.matches ?? [];
    const templateMatches = catalog && trigger.kind === "command" && trigger.leader === "/" &&
        !/\s/.test(trigger.query) && trailing.trim().length === 0
      ? matchTemplateSuggestions(
        catalog,
        trigger.query,
        trigger.tokenStart,
        templateEnd,
      ).filter((item) =>
        item.kind !== "template" ||
        !commandMatches.some((text) => text.toLowerCase() === item.label.toLowerCase())
      )
      : [];
    const merged = mergeCompletionSuggestions(
      currentDraft.length,
      commandAnswer,
      [...contextMatches, ...templateMatches],
    );
    if (!merged.length) return;
    completionRevision = revision;
    completionCaret = caret;
    suggestions.value = merged;
  }).catch((error) => {
    if (!signal.aborted) notice.value = String(error);
  });
};

const chooseCompletion = (item: ComposerSuggestion) => {
  const element = editor.value;
  if (
    !element || completionRevision !== props.view.input.revision ||
    element.selectionStart !== completionCaret
  ) return;
  invalidate();

  if (item.kind === "command") {
    const value = props.view.draft.slice(0, item.tokenStart) + item.text +
      props.view.draft.slice(item.tokenEnd);
    try {
      props.view.setDraft(value);
      notice.value = "";
    } catch (error) {
      showError(error);
      return;
    }
    const nextCaret = item.tokenStart + item.text.length;
    const settledRevision = props.view.input.revision;
    void nextTick(() => {
      element.focus();
      if (props.view.input.revision === settledRevision) {
        element.setSelectionRange(nextCaret, nextCaret);
        if (item.text.startsWith("@") && item.text.endsWith("/")) complete();
      }
    });
    return;
  }

  if (item.kind === "template") {
    const draft = props.view.draft;
    const template = item.template;
    if (template.arguments.length > 0) {
      templatePicker.value = {
        template,
        tokenStart: item.tokenStart,
        tokenEnd: item.tokenEnd,
        originalDraft: draft,
      };
      templateArguments.value = Object.fromEntries(
        template.arguments.map((argument) => [argument.name, argument.default ?? ""]),
      );
      notice.value = "";
      void nextTick(() => {
        templatePickerHost.value?.querySelector<HTMLInputElement>("input")?.focus();
      });
      return;
    }
    insertTemplateInvocation(template, item.tokenStart, item.tokenEnd, draft, {});
    return;
  }

  const beforeDraft = props.view.draft;
  const stripped = stripTriggerToken(beforeDraft, item.tokenStart, item.tokenEnd);
  if (item.kind === "prompt" && item.prompt.arguments.length > 0) {
    if (props.actions?.selectPrompt) {
      if (pendingPrompts.value > 0) return;
      pendingPrompts.value++;
      notice.value = "";
      void props.actions.selectPrompt(item.prompt).then((selected) => {
        if (closed.value) return;
        if (selected !== false && props.view.draft === beforeDraft) {
          try {
            props.view.setDraft(stripped.text);
            notice.value = "";
            const settledRevision = props.view.input.revision;
            void nextTick(() => {
              editor.value?.focus();
              if (props.view.input.revision === settledRevision) {
                editor.value?.setSelectionRange(stripped.caret, stripped.caret);
              }
            });
          } catch (error) {
            showError(error);
          }
        } else {
          editor.value?.focus();
        }
      }).catch((error) => {
        if (!closed.value) showError(error);
      }).finally(() => {
        pendingPrompts.value = Math.max(0, pendingPrompts.value - 1);
      });
      return;
    }
    if (props.actions?.pickContext) {
      onPickContext();
      notice.value = "";
      return;
    }
    return;
  }

  try {
    if (item.kind === "plugin") {
      props.view.input.select({ ...item.attachment, kind: "plugin" });
    } else if (item.kind === "skill") {
      props.view.input.select({ kind: "skill", name: item.skill.name });
    } else {
      props.view.input.select({
        kind: "prompt",
        serverId: item.prompt.serverId,
        name: item.prompt.name,
        arguments: {},
      });
    }
    props.view.setDraft(stripped.text);
    notice.value = "";
  } catch (error) {
    showError(error);
    return;
  }
  const settledRevision = props.view.input.revision;
  void nextTick(() => {
    element.focus();
    if (props.view.input.revision === settledRevision) {
      element.setSelectionRange(stripped.caret, stripped.caret);
    }
  });
};

const stop = closed.value ? () => {} : props.view.subscribe(() => {
  draft.value = props.view.draft;
  items.value = props.view.input.items;
  if (!draft.value.trim() && previewing.value) previewing.value = false;
  if (observedRevision !== props.view.input.revision) {
    observedRevision = props.view.input.revision;
    invalidate();
  }
  if (templatePicker.value && draft.value !== templatePicker.value.originalDraft) {
    closeTemplatePicker();
  }
});

const close = () => {
  closed.value = true;
  composerFocused.value = false;
  composing.value = false;
  if (compositionFrame !== undefined) cancelAnimationFrame(compositionFrame);
  compositionFrame = undefined;
  draft.value = "";
  items.value = [];
  previewing.value = false;
  dragDepth.value = 0;
  pendingPrompts.value = 0;
  templatePicker.value = undefined;
  templateArguments.value = {};
  cachedCatalog = undefined;
  previewAbort?.abort();
  invalidate();
};

props.view.signal.addEventListener("abort", close, { once: true });
onScopeDispose(() => {
  invalidate();
  previewAbort?.abort();
  window.removeEventListener("blur", onWindowBlur);
  window.removeEventListener("focus", onWindowFocus);
  if (compositionFrame !== undefined) cancelAnimationFrame(compositionFrame);
  compositionFrame = undefined;
  cachedCatalog = undefined;
  props.view.signal.removeEventListener("abort", close);
  stop();
});

watch(
  [previewing, draft, previewHost],
  ([active, text, host]) => {
    previewAbort?.abort();
    if (!active || !host || !props.actions?.renderPreview) return;
    if (!text.trim()) {
      const root = host.shadowRoot ?? host.attachShadow({ mode: "open" });
      root.textContent = "";
      return;
    }
    previewAbort = new AbortController();
    const signal = AbortSignal.any([previewAbort.signal, props.view.signal]);
    void Promise.resolve(props.actions.renderPreview(text, host, signal)).catch((error) => {
      if (!signal.aborted) showError(error);
    });
  },
  { flush: "post" },
);

const togglePreview = () => {
  if (closed.value || !props.actions?.renderPreview) return;
  invalidate();
  previewing.value = !previewing.value;
  if (!previewing.value) {
    void nextTick(() => editor.value?.focus());
  }
};

const canDrop = (transfer: DataTransfer | null): boolean => {
  if (!transfer || closed.value || props.disabled) return false;
  const types = Array.from(transfer.types ?? []);
  return (Boolean(props.actions?.uploadFiles) && types.includes("Files")) ||
    (Boolean(props.actions?.dropUris) && types.includes("text/uri-list"));
};

const onDragEnter = (event: DragEvent) => {
  if (!canDrop(event.dataTransfer)) return;
  event.preventDefault();
  dragDepth.value++;
};

const onDragOver = (event: DragEvent) => {
  if (!canDrop(event.dataTransfer)) return;
  event.preventDefault();
  if (event.dataTransfer) event.dataTransfer.dropEffect = "copy";
};

const onDragLeave = (event: DragEvent) => {
  if (dragDepth.value === 0) return;
  if (event.dataTransfer && !canDrop(event.dataTransfer)) return;
  dragDepth.value = Math.max(0, dragDepth.value - 1);
};

const onDrop = (event: DragEvent) => {
  dragDepth.value = 0;
  if (closed.value || props.disabled || !event.dataTransfer) return;
  const files = Array.from(event.dataTransfer.files ?? []);
  if (files.length > 0 && props.actions?.uploadFiles) {
    event.preventDefault();
    notice.value = "";
    void props.actions.uploadFiles(files).catch(showError);
    return;
  }
  if (props.actions?.dropUris) {
    const raw = event.dataTransfer.getData("text/uri-list");
    const uris = raw.split(/\r?\n/).map((line) => line.trim()).filter((line) =>
      line.length > 0 && !line.startsWith("#")
    );
    if (uris.length > 0) {
      event.preventDefault();
      notice.value = "";
      void props.actions.dropUris(uris).catch(showError);
    }
  }
};

const onEditorPaste = (event: ClipboardEvent) => {
  if (closed.value || props.disabled || !props.actions?.uploadFiles || !event.clipboardData) {
    return;
  }
  const files = Array.from(event.clipboardData.files ?? []);
  if (files.length === 0) return;
  if (event.clipboardData.getData("text/plain")) return;
  event.preventDefault();
  notice.value = "";
  void props.actions.uploadFiles(files).catch(showError);
};

const onPreviewKeydown = (event: KeyboardEvent) => {
  if (
    !props.hostShortcuts &&
    event.key === "Enter" && (event.metaKey || event.ctrlKey) &&
    !props.view.signal.aborted && !props.disabled && pendingPrompts.value === 0
  ) {
    event.preventDefault();
    onSubmit();
  }
};

const submitDisabled = computed(() =>
  composing.value || closed.value || props.disabled || pendingPrompts.value > 0 ||
  Boolean(templatePicker.value) ||
  (!draft.value.trim() && !items.value.length) ||
  items.value.some((item) => item.state !== "ready")
);

const canAddContext = computed(() =>
  !closed.value && !props.disabled && Boolean(props.actions?.pickContext)
);

const canPreview = computed(() =>
  !closed.value && Boolean(props.actions?.renderPreview) &&
  (previewing.value || Boolean(draft.value.trim()))
);

watch(
  [composerFocused, composing, submitDisabled, previewing, canAddContext, canPreview, draft, items],
  () => {
    props.actions?.stateChanged?.({
      focused: composerFocused.value,
      composing: composing.value,
      canSubmit: !submitDisabled.value,
      canPreview: canPreview.value,
      canAddContext: canAddContext.value,
      hasDraft: Boolean(draft.value.trim()) || items.value.length > 0,
      hasAttachments: items.value.length > 0,
    });
  },
  { immediate: true, flush: "post" },
);

const onSubmit = () => {
  if (templatePicker.value) {
    confirmTemplate();
    return;
  }
  if (
    composing.value || props.view.signal.aborted || props.disabled || pendingPrompts.value > 0
  ) return;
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
  if (event.key === "Escape" && templatePicker.value) {
    event.preventDefault();
    cancelTemplate();
    return;
  }
  if (event.key === "Escape" && suggestions.value.length) {
    event.preventDefault();
    invalidate();
    return;
  }
  if (event.key === "Tab" && !event.shiftKey && suggestions.value.length) {
    event.preventDefault();
    chooseCompletion(suggestions.value[0]);
    return;
  }
  if (
    (event.key === "ArrowDown" || event.key === "ArrowUp") &&
    suggestions.value.length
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
    !props.hostShortcuts &&
    event.key === "Enter" && (event.metaKey || event.ctrlKey) &&
    // WebKit can emit compositionend before the IME-confirming Enter.
    !event.isComposing && event.keyCode !== 229 && !props.view.signal.aborted &&
    !props.disabled && pendingPrompts.value === 0 &&
    event.currentTarget instanceof HTMLTextAreaElement
  ) {
    event.preventDefault();
    event.currentTarget.form?.requestSubmit();
  }
};

const onEditorInput = (event: Event) => {
  if (!props.view.signal.aborted && event.target instanceof HTMLTextAreaElement) {
    if (templatePicker.value) closeTemplatePicker();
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

const onPickContext = (event?: MouseEvent) => {
  const anchor = event?.currentTarget instanceof HTMLElement ? event.currentTarget : undefined;
  void props.actions?.pickContext?.(anchor).then((restoreEditor) => {
    if (restoreEditor !== false) editor.value?.focus();
  }).catch((error) => notice.value = String(error));
};
</script>

<template>
  <PluginViews v-if="actions?.pluginViews" :host="actions.pluginViews" :localize="localize"
    :signal="view.signal" />
  <form
    ref="form"
    class="mui-composer"
    :data-composer-view-id="view.id"
    :data-dragging="dragging ? 'true' : undefined"
    :aria-label="localize(messages.composer)"
    @submit.prevent="onSubmit"
    @focusin="onFocusIn"
    @focusout="onFocusOut"
    @dragenter="onDragEnter"
    @dragover="onDragOver"
    @dragleave="onDragLeave"
    @drop="onDrop"
  >
    <p v-if="dragging" class="mui-composer-drop-banner" aria-live="polite">
      {{ localize(messages.dropFilesHint) }}
    </p>
    <ul
      v-if="suggestions.length"
      class="mui-completions"
      :aria-label="localize(messages.completions)"
      @keydown="onCompletionsKeydown"
    >
      <li v-for="item in suggestions" :key="item.key">
        <button
          v-if="item.kind === 'command'"
          type="button"
          @mousedown.prevent
          @click="chooseCompletion(item)"
        >{{ item.label }}</button>
        <button
          v-else
          type="button"
          class="mui-completion-rich"
          @mousedown.prevent
          @click="chooseCompletion(item)"
        >
          <span class="mui-completion-head">
            <span class="mui-completion-label">{{ item.label }}</span>
            <span class="mui-completion-kind">
              {{
                item.kind === "skill"
                  ? localize(messages.skillKind)
                  : item.kind === "template"
                  ? localize(messages.promptTemplateKind)
                  : item.serverId
              }}
            </span>
          </span>
          <small v-if="item.description"
            class="mui-completion-detail">{{ item.description }}</small>
        </button>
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
      v-show="!previewing"
      ref="editor"
      class="mui-editor"
      :value="draft"
      :disabled="closed"
      maxlength="64000"
      :placeholder="localize(messages.placeholder)"
      :aria-label="localize(messages.messageInput)"
      @compositionstart="onCompositionStart"
      @compositionend="onCompositionEnd"
      @keydown="onEditorKeydown"
      @input="onEditorInput"
      @paste="onEditorPaste"
      @click="complete"
      @select="complete"
      @keyup="onEditorKeyup"
    />
    <div
      v-if="previewing"
      class="mui-composer-preview"
      role="region"
      tabindex="0"
      :aria-label="localize(messages.preview)"
      @keydown="onPreviewKeydown"
    >
      <div v-if="draft.trim()" ref="previewHost" class="mui-composer-preview-body" />
      <p v-else class="mui-composer-preview-empty">{{ localize(messages.previewEmpty) }}</p>
    </div>
    <section
      v-if="templatePicker"
      ref="templatePickerHost"
      class="mui-template-picker"
      role="dialog"
      :aria-label="localize(messages.promptTemplateArguments)"
      @keydown.esc.stop.prevent="cancelTemplate"
    >
      <header class="mui-template-picker-header">
        <strong>/{{ templatePicker.template.name }}</strong>
        <small v-if="templatePicker.template.description">
          {{ templatePicker.template.description }}
        </small>
      </header>
      <label
        v-for="argument in templatePicker.template.arguments"
        :key="argument.name"
        class="mui-template-argument"
      >
        <span>{{ argument.name }}{{ argument.required ? " *" : "" }}</span>
        <small v-if="argument.description">{{ argument.description }}</small>
        <input
          class="mui-template-argument-input"
          :value="templateArguments[argument.name] ?? argument.default ?? ''"
          :required="argument.required"
          maxlength="4096"
          @keydown="onTemplateArgumentKeydown"
          @input="templateArguments = {
            ...templateArguments,
            [argument.name]: ($event.target as HTMLInputElement).value,
          }"
        >
      </label>
      <p v-if="templateMissingRequired" role="status" class="mui-template-notice">
        {{ localize(messages.promptTemplateMissingRequired, templateMissingRequired.name) }}
      </p>
      <footer class="mui-template-picker-actions">
        <button
          type="button"
          class="mui-button mui-primary"
          :disabled="!!templateMissingRequired || closed || disabled"
          @click="confirmTemplate"
        >{{ localize(messages.promptTemplateInsert) }}</button>
        <button
          type="button"
          class="mui-button"
          @click="cancelTemplate"
        >{{ localize(messages.promptTemplateCancel) }}</button>
      </footer>
    </section>
    <p v-if="notice" role="status" class="mui-composer-notice">{{ notice }}</p>
    <button
      v-if="actions?.pickContext"
      type="button"
      class="mui-button mui-add-context"
      :disabled="closed || disabled"
      @click="onPickContext"
    ><UiIcon name="paperclip" :size="14" />{{ localize(messages.addContext) }}</button>
    <button
      v-if="actions?.renderPreview"
      type="button"
      class="mui-button mui-composer-preview-toggle"
      :disabled="closed || (!previewing && !draft.trim())"
      :aria-pressed="previewing"
      @click="togglePreview"
    ><UiIcon :name="previewing ? 'edit' : 'eye'" :size="14" />{{ previewing ? localize(messages.edit) : localize(messages.preview) }}</button>
    <slot name="leading-actions" />
    <small v-if="!hostShortcuts"
      class="mui-composer-hint">{{ localize(messages.sendShortcut, shortcut) }}</small>
    <slot name="trailing-actions" />
    <button
      class="mui-button mui-submit"
      type="submit"
      :disabled="submitDisabled"
    ><UiIcon name="send" :size="14" />{{ submitLabel ?? localize(messages.send) }}</button>
  </form>
</template>

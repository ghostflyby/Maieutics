import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import { defineComponent, h, nextTick, onScopeDispose, type PropType, ref, shallowRef } from "vue";
import type { ConversationViewState } from "../core/runtime.ts";
import type { ComposerActions, ConversationSubmission } from "./contracts.ts";
import type { CommandCompletion } from "../../maieutics-frontend/frontendInput.ts";
import { MaximumInputCharacters } from "../../maieutics-frontend/frontendInput.ts";
import { useBinding } from "./binding.ts";

const composerProps = {
  actions: { type: Object as PropType<ComposerActions>, default: undefined },
  disabled: { type: Boolean, default: false },
  submitLabel: { type: String, default: undefined },
  view: { type: Object as PropType<ConversationViewState>, required: true },
  localize: {
    type: Function as PropType<ConversationLocalizer>,
    default: formatConversationMessage,
  },
} as const;

/** Independently mountable input. Unmounting preserves the caller-owned view and its draft. */
export const ConversationComposer = defineComponent({
  name: "ConversationComposer",
  props: composerProps,
  emits: { submit: (_submission: ConversationSubmission) => true },
  setup(props, { emit }) {
    return useBinding(() => props.view, (view) => {
      const key = Symbol("composer");
      const shortcut = /Mac|iPhone|iPad/.test(navigator.platform) ? "⌘Enter" : "Ctrl+Enter";
      const draft = ref(view.draft);
      const items = shallowRef(view.input.items);
      const editor = ref<HTMLTextAreaElement>();
      const suggestions = shallowRef<CommandCompletion>();
      const notice = ref("");
      let completion: AbortController | undefined;
      let completionRevision = -1, completionCaret = -1;
      const invalidate = () => {
        completion?.abort();
        suggestions.value = undefined;
      };
      const showError = (error: unknown) => {
        notice.value = error && typeof error === "object" && "code" in error &&
            error.code === "input_capacity"
          ? props.localize(messages.inputCapacity, MaximumInputCharacters)
          : props.localize(messages.invalidSubmission);
      };
      const complete = () => {
        invalidate();
        const element = editor.value;
        if (
          !element || !props.actions?.complete ||
          element.selectionStart !== element.selectionEnd || !/^\s*[%/]/.test(view.draft)
        ) return;
        completion = new AbortController();
        const signal = AbortSignal.any([completion.signal, view.signal]);
        const revision = view.input.revision, caret = element.selectionStart;
        void props.actions.complete(view.draft, caret, signal).then((answer) => {
          if (
            signal.aborted || view.input.revision !== revision ||
            editor.value?.selectionStart !== caret ||
            editor.value.selectionEnd !== caret
          ) return;
          if (
            answer.tokenStart < 0 || answer.tokenEnd < answer.tokenStart ||
            answer.tokenEnd > view.draft.length || answer.matches.length > 128
          ) return;
          completionRevision = revision;
          completionCaret = caret;
          suggestions.value = answer;
        }).catch((error) => {
          if (!signal.aborted) notice.value = String(error);
        });
      };
      const chooseCompletion = (text: string) => {
        const answer = suggestions.value, element = editor.value;
        if (
          !answer || !element || completionRevision !== view.input.revision ||
          element.selectionStart !== completionCaret
        ) return;
        const value = view.draft.slice(0, answer.tokenStart) + text +
          view.draft.slice(answer.tokenEnd);
        invalidate();
        try {
          view.setDraft(value);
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
      const closed = ref(view.signal.aborted);
      let observedRevision = view.input.revision;
      const stop = closed.value ? () => {} : view.subscribe(() => {
        draft.value = view.draft;
        items.value = view.input.items;
        if (observedRevision !== view.input.revision) {
          observedRevision = view.input.revision;
          invalidate();
        }
      });
      const close = () => {
        closed.value = true;
        draft.value = "";
        items.value = [];
        invalidate();
      };
      view.signal.addEventListener("abort", close, { once: true });
      onScopeDispose(() => {
        invalidate();
        view.signal.removeEventListener("abort", close);
        stop();
      });
      return () =>
        h("form", {
          key,
          class: "mui-composer",
          "data-composer-view-id": view.id,
          "aria-label": props.localize(messages.composer),
          onSubmit: (event: SubmitEvent) => {
            event.preventDefault();
            if (view.signal.aborted || props.disabled) return;
            if (view.input.empty || !view.input.ready) return;
            try {
              const submission = view.captureSubmission();
              notice.value = "";
              if (!view.input.empty && view.input.ready) emit("submit", submission);
            } catch (error) {
              showError(error);
            }
          },
        }, [
          h("textarea", {
            ref: editor,
            class: "mui-editor",
            value: draft.value,
            disabled: closed.value,
            maxlength: 64_000,
            placeholder: props.localize(messages.placeholder),
            "aria-label": props.localize(messages.messageInput),
            onKeydown: (event: KeyboardEvent) => {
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
                    event.currentTarget.form?.querySelectorAll<HTMLButtonElement>(
                      ".mui-completions button",
                    ) ?? [],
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
                !event.isComposing && event.keyCode !== 229 && !view.signal.aborted &&
                !props.disabled &&
                event.currentTarget instanceof HTMLTextAreaElement
              ) {
                event.preventDefault();
                event.currentTarget.form?.requestSubmit();
              }
            },
            onInput: (event: Event) => {
              if (!view.signal.aborted && event.target instanceof HTMLTextAreaElement) {
                view.setDraft(event.target.value);
                if (!("isComposing" in event && event.isComposing)) complete();
              }
            },
            onClick: complete,
            onSelect: complete,
            onKeyup: (event: KeyboardEvent) => {
              if (["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) complete();
            },
          }),
          suggestions.value?.matches.length
            ? h(
              "ul",
              {
                class: "mui-completions",
                "aria-label": props.localize(messages.completions),
                onKeydown: (event: KeyboardEvent) => {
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
                  const next = (index + (event.key === "ArrowDown" ? 1 : -1) + buttons.length) %
                    buttons.length;
                  buttons[next]?.focus();
                },
              },
              suggestions.value.matches.map((text) =>
                h(
                  "li",
                  { key: text },
                  h("button", {
                    type: "button",
                    onMousedown: (event: MouseEvent) => event.preventDefault(),
                    onClick: () => chooseCompletion(text),
                  }, text),
                )
              ),
            )
            : null,
          h(
            "ul",
            { class: "mui-context", "aria-label": props.localize(messages.selectedContext) },
            items.value.map((item) =>
              h("li", { key: item.id, "data-context-state": item.state }, [
                h("span", item.label),
                item.state === "pending"
                  ? h("span", { role: "status" }, props.localize(messages.uploading))
                  : null,
                item.error ? h("span", { role: "alert" }, item.error) : null,
                h("button", {
                  type: "button",
                  disabled: closed.value || props.disabled,
                  onClick: () => view.input.remove(item.id),
                  "aria-label": props.localize(messages.removeContext, item.label),
                }, "×"),
              ])
            ),
          ),
          props.actions?.pickContext
            ? h("button", {
              type: "button",
              class: "mui-add-context",
              disabled: closed.value || props.disabled,
              onClick: () => {
                void props.actions?.pickContext?.().then(() => editor.value?.focus()).catch((
                  error,
                ) => notice.value = String(error));
              },
            }, props.localize(messages.addContext))
            : null,
          notice.value ? h("p", { role: "status" }, notice.value) : null,
          h(
            "small",
            { class: "mui-composer-hint" },
            props.localize(messages.sendShortcut, shortcut),
          ),
          h("button", {
            class: "mui-button mui-submit",
            type: "submit",
            disabled: closed.value || props.disabled ||
              (!draft.value.trim() && !items.value.length) || items.value.some((item) =>
                item.state !== "ready"
              ),
          }, props.submitLabel ?? props.localize(messages.send)),
        ]);
    });
  },
});

import messages from "./locales/en.json" with { type: "json" };
import { formatOutputMessage } from "./localization.ts";
import type { OutputLocalizer } from "./types.d.ts";
/// <reference lib="dom" />
import {
  createApp,
  defineComponent,
  h,
  nextTick,
  reactive,
  shallowRef,
  watch,
} from "@vue/runtime-dom";
import type { App, ShallowRef } from "@vue/runtime-dom";

import type { FormMessage, FormRenderer } from "./types.d.ts";
export type { FormMessage, FormRenderer } from "./types.d.ts";
interface Field {
  name: string;
  label: string;
  type: string;
  choices: { value: string; label: string }[];
  required: boolean;
  placeholder?: string;
}
interface FormState {
  title?: string;
  fields: Field[];
  values: Record<string, unknown>;
  submitLabel?: string;
  cancelLabel?: string;
}
interface Model {
  state: FormState;
  live: boolean;
}
interface View {
  modelId: string;
  snapshot: boolean;
  slot: ShallowRef<Model>;
  app: App;
  element: HTMLElement;
}

/** Tolerantly decode bounded plain form data, never component code. */
export function readFormState(value: unknown): FormState {
  const state = isRecord(value) ? value : {};
  if (Array.isArray(state.fields) && state.fields.length > 128) {
    throw new Error("form_fields_limit");
  }
  const names = new Set<string>();
  const fields: Field[] = [];
  for (const item of (Array.isArray(state.fields) ? state.fields : [])) {
    if (!isRecord(item) || typeof item.name !== "string" || !item.name || names.has(item.name)) {
      continue;
    }
    names.add(item.name);
    if (Array.isArray(item.choices) && item.choices.length > 128) {
      throw new Error("form_options_limit");
    }
    const choices = (Array.isArray(item.choices) ? item.choices : []).flatMap((choice) =>
      typeof choice === "string"
        ? [{ value: choice, label: choice }]
        : isRecord(choice) && typeof choice.value === "string"
        ? [{
          value: choice.value,
          label: typeof choice.label === "string" ? choice.label : choice.value,
        }]
        : []
    );
    fields.push({
      name: item.name,
      label: typeof item.label === "string" ? item.label : item.name,
      type: typeof item.type === "string" ? item.type : "text",
      choices,
      required: item.required === true,
      placeholder: typeof item.placeholder === "string" ? item.placeholder : undefined,
    });
  }
  return {
    title: typeof state.title === "string" ? state.title : undefined,
    fields,
    values: isRecord(state.values) ? state.values : {},
    submitLabel: typeof state.submitLabel === "string" ? state.submitLabel : undefined,
    cancelLabel: typeof state.cancelLabel === "string" ? state.cancelLabel : undefined,
  };
}

const Form = defineComponent({
  props: ["model", "send", "localize"],
  setup(props) {
    const draft = reactive<Record<string, unknown>>(Object.create(null));
    const model = props.model as ShallowRef<Model>;
    const t = props.localize as OutputLocalizer;
    watch(() => model.value.state, (state, previous) => {
      const names = new Set(state.fields.map((field) => field.name));
      for (const name of Object.keys(draft)) if (!names.has(name)) delete draft[name];
      for (const field of state.fields) {
        if (
          !(field.name in draft) ||
          !Object.is(state.values[field.name], previous?.values[field.name])
        ) {
          draft[field.name] = state.values[field.name] ?? (field.type === "boolean" ? false : "");
        }
      }
    }, { immediate: true, flush: "sync" });
    const control = (field: Field) => {
      const common = { name: field.name, required: field.required, "aria-label": field.label };
      const onInput = (event: Event) => {
        const target = event.target as HTMLInputElement;
        draft[field.name] = field.type === "boolean"
          ? target.checked
          : field.type === "number" && target.value !== "" && Number.isFinite(target.valueAsNumber)
          ? target.valueAsNumber
          : target.value;
      };
      if (field.type === "choice") {
        return h(
          "select",
          { ...common, value: draft[field.name], onChange: onInput },
          field.choices.map((choice) =>
            h("option", { key: choice.value, value: choice.value }, choice.label)
          ),
        );
      }
      return h("input", {
        ...common,
        placeholder: field.placeholder,
        type: field.type === "boolean"
          ? "checkbox"
          : ["password", "number"].includes(field.type)
          ? field.type
          : "text",
        ...(field.type === "number" ? { step: "any" } : {}),
        ...(field.type === "boolean"
          ? { checked: draft[field.name] === true }
          : { value: draft[field.name] }),
        onInput,
      });
    };
    const send = (name: "submit" | "cancel") => {
      if (!model.value.live) return;
      props.send(name, name === "submit" ? { values: { ...draft } } : undefined);
    };
    return () => {
      const { state, live } = model.value;
      return h("form", {
        class: "maieutics-form",
        onSubmit: (event: Event) => {
          event.preventDefault();
          send("submit");
        },
      }, [
        state.title === undefined ? null : h("div", { class: "title" }, state.title),
        live ? null : h("div", { class: "stale" }, t(messages.formSnapshot)),
        h("fieldset", { disabled: !live }, [
          ...state.fields.map((field) =>
            h("label", { key: field.name, class: "row" }, [
              h("span", field.label),
              control(field),
            ])
          ),
          h("div", { class: "actions" }, [
            h(
              "button",
              { type: "submit", class: "submit" },
              state.submitLabel ?? t(messages.submit),
            ),
            h(
              "button",
              { type: "button", class: "cancel", onClick: () => send("cancel") },
              state.cancelLabel ?? t(messages.cancel),
            ),
          ]),
        ]),
      ]);
    };
  },
});

const CSS =
  `:host{font-family:var(--mui-font-family,var(--vscode-font-family,system-ui));font-size:var(--mui-body-font-size,var(--vscode-font-size,13px));color:var(--mui-text,var(--vscode-foreground,inherit));color-scheme:var(--mui-color-scheme)}
*,*::before,*::after{box-sizing:border-box}
.maieutics-form{max-width:520px}.title{font-weight:600;margin:4px 0}.stale{opacity:.65;font-style:italic;color:var(--mui-muted,var(--vscode-descriptionForeground,inherit))}
fieldset{border:0;padding:0;margin:0}.row{display:flex;align-items:center;gap:8px;margin:6px 0}.row>span{min-width:110px}
.row input:not([type=checkbox]),select{flex:1;min-width:0;font:inherit;color:var(--mui-text,var(--vscode-input-foreground,inherit));background:var(--mui-editor-surface,var(--vscode-input-background,transparent));border:1px solid var(--mui-editor-border,var(--vscode-input-border,var(--mui-border,#888)));border-radius:var(--mui-control-radius,2px);padding:var(--mui-space-1,4px) var(--mui-space-2,8px);min-block-size:var(--mui-control-height,26px)}
select{background:var(--mui-dropdown-surface,var(--vscode-dropdown-background,var(--mui-editor-surface,transparent)));color:var(--mui-dropdown-text,var(--vscode-dropdown-foreground,inherit));border-color:var(--mui-dropdown-border,var(--vscode-dropdown-border,var(--mui-editor-border,#888)))}
select option,select optgroup{background:var(--mui-dropdown-surface,var(--vscode-dropdown-background,Canvas));color:var(--mui-dropdown-text,var(--vscode-dropdown-foreground,CanvasText))}
input::placeholder{color:var(--mui-placeholder,var(--mui-muted,var(--vscode-input-placeholderForeground,#888)))}
.row input[type=checkbox]{accent-color:var(--mui-accent,var(--vscode-button-background,#3451b2));cursor:pointer;margin:0}
.actions{display:flex;gap:8px;margin-top:8px}
button{min-block-size:var(--mui-control-height,26px);padding:var(--mui-space-1,4px) var(--mui-space-3,12px);border-radius:var(--mui-control-radius,2px);font:inherit;font-weight:500;cursor:pointer}
.submit{background:var(--mui-accent,var(--vscode-button-background,#3451b2));color:var(--mui-accent-text,var(--vscode-button-foreground,white));border:1px solid var(--mui-accent-border,var(--vscode-button-border,transparent))}
.submit:hover:not(:disabled){background:var(--mui-accent-hover,var(--vscode-button-hoverBackground,var(--mui-accent,#3451b2)))}
.cancel{background:var(--mui-control-surface,var(--vscode-button-secondaryBackground,transparent));color:var(--mui-control-text,var(--vscode-button-secondaryForeground,inherit));border:1px solid var(--mui-control-border,var(--mui-border,var(--vscode-panel-border,#888)))}
.cancel:hover:not(:disabled){background:var(--mui-control-hover,var(--vscode-button-secondaryHoverBackground,var(--mui-hover,#8882)))}
:is(button,input,select):focus-visible{outline:var(--mui-focus-width,2px) solid var(--mui-focus,var(--vscode-focusBorder,#0078d4));outline-offset:var(--mui-focus-offset,1px)}
fieldset:disabled :is(button,input,select){opacity:.55;cursor:not-allowed}`;

/** Vue form renderer shared by notebook and standalone hosts. The host owns transport subscriptions. */
export function createFormRenderer(
  options: {
    sendMessage(message: FormMessage): void;
    activeView?(viewId: string): boolean;
    localize?: OutputLocalizer;
  },
): FormRenderer {
  const views = new Map<string, View>();
  let closed = false;
  const release = (id: string) => {
    const view = views.get(id);
    if (!view) return;
    views.delete(id);
    try {
      view.app.unmount();
    } finally {
      if (!view.snapshot) {
        options.sendMessage({
          source: "maieutics-form",
          type: "unmount",
          modelId: view.modelId,
          viewId: id,
        });
      }
    }
  };
  const disposeOutput = (id?: string) => {
    const errors: unknown[] = [];
    for (const key of id === undefined ? [...views.keys()] : [id]) {
      try {
        release(key);
      } catch (error) {
        errors.push(error);
      }
    }
    if (errors.length) throw new AggregateError(errors, "form_disposal_failed");
  };
  return {
    render(id, value, element) {
      if (closed) throw new Error("form_renderer_disposed");
      if (
        !isRecord(value) || value.version !== 1 || typeof value.modelId !== "string" ||
        !value.modelId
      ) {
        throw new Error("invalid_form");
      }
      const modelId = value.modelId;
      const snapshot = value.snapshot === true;
      const existing = views.get(id);
      if (
        existing && existing.element === element && existing.modelId === modelId &&
        existing.snapshot === snapshot
      ) {
        if (!existing.slot.value.live) {
          existing.slot.value = { state: readFormState(value.state), live: false };
        }
        return;
      }
      release(id);
      if (views.size >= 128) throw new Error("form_view_limit");
      const shared = snapshot
        ? undefined
        : [...views].find(([id, view]) =>
          !view.snapshot && view.modelId === modelId && options.activeView?.(id) !== false
        )?.[1];
      const slot = shared?.slot ??
        shallowRef<Model>({ state: readFormState(value.state), live: false });
      const root = element.shadowRoot ?? element.attachShadow({ mode: "open" });
      root.replaceChildren();
      const style = document.createElement("style");
      style.textContent = CSS;
      const container = document.createElement("div");
      root.append(style, container);
      const app = createApp(Form, {
        model: slot,
        localize: options.localize ?? formatOutputMessage,
        send(name: "submit" | "cancel", payload?: { values: Record<string, unknown> }) {
          if (!closed && views.has(id) && slot.value.live && !snapshot) {
            options.sendMessage({
              source: "maieutics-form",
              type: "event",
              modelId,
              viewId: id,
              name,
              ...(payload ? { payload } : {}),
            });
          }
        },
      });
      app.mount(container);
      views.set(id, { modelId, snapshot, slot, app, element });
      if (!snapshot) {
        options.sendMessage({ source: "maieutics-form", type: "mount", modelId, viewId: id });
      }
    },
    async receive(message) {
      if (
        closed || !isRecord(message) || message.source !== "maieutics-form" ||
        !["state", "closed"].includes(String(message.type))
      ) return;
      const slots = new Set(
        [...views].filter(([id, view]) =>
          !view.snapshot && view.modelId === message.modelId && options.activeView?.(id) !== false
        ).map(([, view]) => view.slot),
      );
      for (const slot of slots) {
        slot.value = message.type === "closed"
          ? { ...slot.value, live: false }
          : { state: readFormState(message.state), live: true };
      }
      await nextTick();
    },
    disposeOutput,
    dispose() {
      if (closed) return;
      closed = true;
      disposeOutput();
    },
  };
}
function isRecord(value: unknown): value is Record<string, unknown> {
  return typeof value === "object" && value !== null && !Array.isArray(value);
}

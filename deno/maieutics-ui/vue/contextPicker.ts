import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import { defineComponent, h, type PropType, ref, shallowRef } from "vue";
import type {
  InputContext,
  PromptChoice,
  SkillChoice,
} from "../../maieutics-frontend/frontendInput.ts";

/** Host-independent discovery and prompt-argument form. The host retains upload and catalog authority. */
export const ConversationContextPicker = defineComponent({
  name: "ConversationContextPicker",
  props: {
    localize: {
      type: Function as PropType<ConversationLocalizer>,
      default: formatConversationMessage,
    },
    skills: { type: Array as PropType<readonly SkillChoice[]>, required: true },
    prompts: { type: Array as PropType<readonly PromptChoice[]>, required: true },
    onSelect: { type: Function as PropType<(context: InputContext) => void>, required: true },
    onFile: { type: Function as PropType<() => void>, required: true },
    onClose: { type: Function as PropType<() => void>, required: true },
  },
  setup(props) {
    const query = ref("");
    const prompt = shallowRef<PromptChoice>();
    const arguments_ = ref<Record<string, string>>({});
    const notice = ref("");
    const select = (context: InputContext) => {
      try {
        props.onSelect(context);
        notice.value = "";
      } catch {
        notice.value = props.localize(messages.contextSelectionFailed);
      }
    };
    return () =>
      h("section", {
        class: "mui-context-picker",
        role: "dialog",
        "aria-label": props.localize(messages.addContext),
      }, [
        h(
          "button",
          { type: "button", onClick: props.onClose },
          props.localize(messages.closeContext),
        ),
        notice.value ? h("p", { role: "alert" }, notice.value) : null,
        prompt.value
          ? h("form", {
            onSubmit: (event: SubmitEvent) => {
              event.preventDefault();
              if (prompt.value) {
                select({
                  kind: "prompt",
                  serverId: prompt.value.serverId,
                  name: prompt.value.name,
                  arguments: { ...arguments_.value },
                });
              }
            },
          }, [
            h("h2", prompt.value.name),
            ...prompt.value.arguments.map((argument) =>
              h("label", { key: argument.name }, [
                argument.name,
                argument.required ? " *" : "",
                argument.description ? h("small", argument.description) : null,
                h("input", {
                  required: argument.required,
                  value: arguments_.value[argument.name] ?? "",
                  maxlength: 16_000,
                  onInput: (event: Event) => {
                    if (event.target instanceof HTMLInputElement) {
                      arguments_.value[argument.name] = event.target.value;
                    }
                  },
                }),
              ])
            ),
            h("button", { type: "submit" }, props.localize(messages.addPrompt)),
            h("button", {
              type: "button",
              onClick: () => prompt.value = undefined,
            }, props.localize(messages.backContext)),
          ])
          : [
            h("label", [
              props.localize(messages.searchContext),
              h("input", {
                type: "search",
                value: query.value,
                onInput: (event: Event) => {
                  if (event.target instanceof HTMLInputElement) query.value = event.target.value;
                },
              }),
            ]),
            h(
              "button",
              { type: "button", onClick: props.onFile },
              props.localize(messages.selectFile),
            ),
            h(
              "ul",
              props.skills.filter((item) =>
                `${item.name} ${item.description}`.toLowerCase().includes(query.value.toLowerCase())
              )
                .map((item) =>
                  h(
                    "li",
                    { key: `skill:${item.name}` },
                    h("button", {
                      type: "button",
                      onClick: () => select({ kind: "skill", name: item.name }),
                    }, [item.name, h("small", item.description)]),
                  )
                ),
            ),
            h(
              "ul",
              props.prompts.filter((item) =>
                item.referencable &&
                `${item.serverId} ${item.name} ${item.description ?? ""}`.toLowerCase().includes(
                  query.value.toLowerCase(),
                )
              )
                .map((item) =>
                  h(
                    "li",
                    { key: `prompt:${item.serverId}:${item.name}` },
                    h("button", {
                      type: "button",
                      onClick: () => {
                        prompt.value = item;
                        arguments_.value = {};
                      },
                    }, `${item.serverId} / ${item.name}`),
                  )
                ),
            ),
          ],
      ]);
  },
});

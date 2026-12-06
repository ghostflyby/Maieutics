import { defaultLocalizer, formatMessage, type Localizer } from "../localize.ts";
import { defineComponent, h, type PropType, reactive, ref, watch } from "vue";
import type { RequestModel } from "../contracts.ts";

/** One sensitive form owns only its unsent fields, not request or transport lifetime. */
export const RequestForm = defineComponent({
  name: "RequestForm",
  props: {
    localize: { type: Function as PropType<Localizer>, default: defaultLocalizer },
    model: { type: Object as PropType<RequestModel>, required: true },
  },
  setup(props) {
    const values = reactive(new Map<string, string | boolean>());
    const localError = ref("");
    watch(() => props.model.request.requestId, () => {
      values.clear();
      localError.value = "";
    });
    return () => {
      const m = props.model;
      const t = props.localize;
      const request = m.request;
      const schema = record(request.schema);
      const properties = record(schema.properties);
      const fields = Object.entries(properties);
      const approval = request.kind === "approval";
      const structured = request.kind === "request" || request.kind === "elicitation";
      const tooLarge = fields.length > 64 || String(schema.description ?? "").length > 64_000;
      const submit = (action: string) => {
        localError.value = "";
        try {
          let result: unknown = "";
          if (structured) {
            result = Object.fromEntries(
              fields.filter(([name, field]) =>
                values.has(name) || record(field).default !== undefined ||
                record(field).type === "boolean"
              ).map(([name, field]) => {
                const rule = record(field);
                const value = values.get(name) ?? rule.default ??
                  (rule.type === "boolean" ? false : undefined);
                if (rule.type === "number" || rule.type === "integer") {
                  const number = Number(value);
                  if (
                    !Number.isFinite(number) ||
                    (rule.type === "integer" && !Number.isInteger(number))
                  ) throw new Error(t("invalidNumber", name));
                  return [name, number];
                }
                if (rule.type === "object" || rule.type === "array") {
                  return [name, JSON.parse(String(value))];
                }
                return [name, value];
              }),
            );
          } else if (!approval) result = values.get("input") ?? "";
          if (action === "accept" && structured && Array.isArray(schema.required)) {
            for (const name of schema.required) {
              if (!(name in record(result))) throw new Error(t("requiredField", String(name)));
            }
          }
          m.onAnswer(action, structured ? JSON.stringify(result) : String(result));
        } catch (error) {
          localError.value = error instanceof Error ? error.message : t("checkInput");
        }
      };
      return h("form", {
        class: "mweb-request",
        "aria-label": t("answerRequest"),
        onSubmit: (e: SubmitEvent) => {
          e.preventDefault();
          if (!m.busy && !tooLarge) submit("accept");
        },
      }, [
        h("h2", approval ? t("approvalNeeded") : t("answerNeeded")),
        h("p", request.prompt ?? t("enterValue")),
        request.tool ? h("p", t("toolName", request.tool)) : null,
        schema.description ? h("pre", String(schema.description)) : null,
        tooLarge ? h("p", { role: "alert" }, t("requestDisplayLimit")) : null,
        ...(!approval && !tooLarge
          ? structured
            ? fields.map(([name, field]) => {
              const rule = record(field);
              const choices = Array.isArray(rule.enum) ? rule.enum.slice(0, 64) : undefined;
              const type = rule.type;
              const common = {
                disabled: m.busy,
                onChange: (e: Event) => values.set(name, (e.target as HTMLInputElement).value),
              };
              const control = type === "boolean"
                ? h("input", {
                  type: "checkbox",
                  disabled: m.busy,
                  checked: (values.get(name) ?? rule.default) === true,
                  onChange: (e: Event) => values.set(name, (e.target as HTMLInputElement).checked),
                })
                : choices
                ? h("select", { ...common, value: values.get(name) ?? rule.default ?? "" }, [
                  h("option", { value: "", disabled: true }, t("chooseOption")),
                  ...choices.map((value) => h("option", { value: String(value) }, String(value))),
                ])
                : h("input", {
                  ...common,
                  type: type === "number" || type === "integer" ? "number" : "text",
                  step: type === "integer" ? "1" : "any",
                  value: values.get(name) ?? rule.default ?? "",
                  maxlength: 64_000,
                  onInput: common.onChange,
                });
              return h("label", { key: name }, [
                String(rule.title ?? name),
                control,
                rule.description ? h("small", String(rule.description)) : null,
              ]);
            })
            : [
              h("label", [
                t("input"),
                h("input", {
                  type: request.password ? "password" : "text",
                  autocomplete: "off",
                  maxlength: 64_000,
                  disabled: m.busy,
                  value: values.get("input") ?? "",
                  onInput: (e: Event) => values.set("input", (e.target as HTMLInputElement).value),
                }),
              ]),
            ]
          : []),
        localError.value || m.error
          ? h(
            "p",
            { role: "alert", class: "mweb-error" },
            localError.value || formatMessage(t, m.error ?? ""),
          )
          : null,
        h(
          "button",
          { type: "submit", disabled: m.busy || tooLarge, class: "mweb-primary" },
          approval ? t("allowOnce") : t("submitAnswer"),
        ),
        approval && request.allowAlways !== false
          ? h("button", {
            type: "button",
            disabled: m.busy || tooLarge,
            onClick: () => submit("always"),
          }, t("allowForSession"))
          : null,
        h(
          "button",
          { type: "button", disabled: m.busy, onClick: () => m.onAnswer("decline", "") },
          approval ? t("denyRequest") : t("declineRequest"),
        ),
      ]);
    };
  },
});
export function record(value: unknown): Record<string, unknown> {
  return value && typeof value === "object" && !Array.isArray(value)
    ? value as Record<string, unknown>
    : {};
}

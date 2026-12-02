import { h } from "vue";
import { boundComponent } from "./binding.ts";
import type { AppearanceModel, SettingsModel } from "../contracts.ts";
export const AppearanceSettings = boundComponent<AppearanceModel>(
  "AppearanceSettings",
  (m) =>
    h("section", { class: "mweb-settings", "aria-label": "外观设置" }, [
      h("h2", "外观"),
      h("label", [
        "主题",
        h("select", {
          value: m.theme,
          onChange: (e: Event) => m.onTheme((e.target as HTMLSelectElement).value),
        }, [h("option", { value: "light" }, "浅色"), h("option", { value: "dark" }, "深色")]),
      ]),
    ]),
);
export const SessionSettings = boundComponent<SettingsModel>(
  "SessionSettings",
  (m) =>
    h("section", { class: "mweb-settings", "aria-label": "会话设置" }, [
      h("h2", "会话设置 · 下一轮生效"),
      ...(["humanRequests", "imageOutput"] as const).map((key) =>
        h("label", [
          key === "humanRequests" ? "允许向人类提问" : "人类输出目标可以读图",
          h("input", {
            type: "checkbox",
            checked: m.interaction[key],
            disabled: m.disabled,
            onChange: (e: Event) => m.onChange({ [key]: (e.target as HTMLInputElement).checked }),
          }),
        ])
      ),
      h("label", [
        "模型配置",
        h("select", {
          value: m.profileId ?? "",
          disabled: m.disabled,
          onChange: (e: Event) => m.onProfile((e.target as HTMLSelectElement).value),
        }, [
          h("option", { value: "", disabled: true }, "选择下一轮模型配置"),
          ...m.profiles.map((p) =>
            h("option", { value: p.id }, `${p.id} · ${p.provider}/${p.model}`)
          ),
        ]),
      ]),
    ]),
);
export const ConnectionInfo = boundComponent<{ workspace: string; origin: string }>(
  "ConnectionInfo",
  (m) =>
    h("section", { class: "mweb-settings" }, [
      h("h2", "连接信息"),
      h("p", m.workspace),
      h("p", m.origin),
    ]),
);

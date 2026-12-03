import { h } from "vue";
import { boundComponent } from "./binding.ts";
import type { AppearanceModel, SettingsModel } from "../contracts.ts";
export const AppearanceSettings = boundComponent<AppearanceModel>(
  "AppearanceSettings",
  (m, t) =>
    h("section", { class: "mweb-settings", "aria-label": t("外观设置") }, [
      h("h2", t("外观")),
      h("label", [
        t("主题"),
        h("select", {
          value: m.theme,
          onChange: (e: Event) => m.onTheme((e.target as HTMLSelectElement).value),
        }, [h("option", { value: "light" }, t("浅色")), h("option", { value: "dark" }, t("深色"))]),
      ]),
      m.onLocale
        ? h("label", [
          t("语言"),
          h("select", {
            value: m.locale ?? "zh-CN",
            onChange: (e: Event) => m.onLocale?.((e.target as HTMLSelectElement).value),
          }, [
            h("option", { value: "zh-CN" }, "简体中文"),
            h("option", { value: "en" }, "English"),
          ]),
        ])
        : null,
      m.onMotion
        ? h("label", [
          t("减少动态效果"),
          h("select", {
            value: m.motion ?? "auto",
            onChange: (e: Event) => m.onMotion?.((e.target as HTMLSelectElement).value),
          }, [
            h("option", { value: "auto" }, t("跟随系统")),
            h("option", { value: "reduce" }, t("始终减少")),
            h("option", { value: "full" }, t("完整动态效果")),
          ]),
        ])
        : null,
    ]),
);
export const SessionSettings = boundComponent<SettingsModel>(
  "SessionSettings",
  (m, t) =>
    h("section", { class: "mweb-settings", "aria-label": t("会话设置") }, [
      h("h2", t("会话设置 · 下一轮生效")),
      ...(["humanRequests", "imageOutput"] as const).map((key) =>
        h("label", [
          key === "humanRequests" ? t("允许向人类提问") : t("人类输出目标可以读图"),
          h("input", {
            type: "checkbox",
            checked: m.interaction[key],
            disabled: m.disabled,
            onChange: (e: Event) => m.onChange({ [key]: (e.target as HTMLInputElement).checked }),
          }),
        ])
      ),
      h("label", [
        t("模型配置"),
        h("select", {
          value: m.profileId ?? "",
          disabled: m.disabled,
          onChange: (e: Event) => m.onProfile((e.target as HTMLSelectElement).value),
        }, [
          h("option", { value: "", disabled: true }, t("选择下一轮模型配置")),
          ...m.profiles.map((p) =>
            h("option", { value: p.id }, `${p.id} · ${p.provider}/${p.model}`)
          ),
        ]),
      ]),
    ]),
);
export const ConnectionInfo = boundComponent<{ workspace: string; origin: string }>(
  "ConnectionInfo",
  (m, t) =>
    h("section", { class: "mweb-settings" }, [
      h("h2", t("连接信息")),
      h("p", m.workspace),
      h("p", m.origin),
    ]),
);

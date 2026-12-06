import { h } from "vue";
import { boundComponent } from "./binding.ts";
import type { AppearanceModel, SettingsModel } from "../contracts.ts";
export const AppearanceSettings = boundComponent<AppearanceModel>(
  "AppearanceSettings",
  (m, t) =>
    h("section", { class: "mweb-settings", "aria-label": t("appearanceSettings") }, [
      h("h2", t("appearance")),
      h("label", [
        t("theme"),
        h("select", {
          value: m.theme,
          onChange: (e: Event) => m.onTheme((e.target as HTMLSelectElement).value),
        }, [
          h("option", { value: "light" }, t("lightTheme")),
          h("option", { value: "dark" }, t("darkTheme")),
        ]),
      ]),
      m.onLocale
        ? h("label", [
          t("language"),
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
          t("reduceMotion"),
          h("select", {
            value: m.motion ?? "auto",
            onChange: (e: Event) => m.onMotion?.((e.target as HTMLSelectElement).value),
          }, [
            h("option", { value: "auto" }, t("systemMotion")),
            h("option", { value: "reduce" }, t("alwaysReduceMotion")),
            h("option", { value: "full" }, t("fullMotion")),
          ]),
        ])
        : null,
    ]),
);
export const SessionSettings = boundComponent<SettingsModel>(
  "SessionSettings",
  (m, t) =>
    h("section", { class: "mweb-settings", "aria-label": t("sessionSettings") }, [
      h("h2", t("sessionSettingsNextTurn")),
      ...(["humanRequests", "imageOutput"] as const).map((key) =>
        h("label", [
          key === "humanRequests" ? t("allowHumanRequests") : t("allowImageOutput"),
          h("input", {
            type: "checkbox",
            checked: m.interaction[key],
            disabled: m.disabled,
            onChange: (e: Event) => m.onChange({ [key]: (e.target as HTMLInputElement).checked }),
          }),
        ])
      ),
      h("label", [
        t("modelProfile"),
        h("select", {
          value: m.profileId ?? "",
          disabled: m.disabled,
          onChange: (e: Event) => m.onProfile((e.target as HTMLSelectElement).value),
        }, [
          h("option", { value: "", disabled: true }, t("chooseModelProfile")),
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
      h("h2", t("connectionInfo")),
      h("p", m.workspace),
      h("p", m.origin),
    ]),
);

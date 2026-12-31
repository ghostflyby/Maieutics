import zh from "./locales/zh-CN.json" with { type: "json" };
import en from "./locales/en.json" with { type: "json" };
import {
  type ConversationLocalizer,
  formatConversationMessage,
} from "../maieutics-ui/localization.ts";

export type MessageKey = keyof typeof en;
export type Localizer = (key: MessageKey, ...args: readonly (string | number)[]) => string;
export type BrowserMessage = string | {
  readonly key: MessageKey;
  readonly args?: readonly (number | BrowserMessage)[];
};
let chinese: typeof import("./chinese.ts") | undefined;

export async function loadLocale(locale: string) {
  if (locale !== "en" && !chinese) chinese = await import("./chinese.ts");
}

/** Locale belongs to the caller; components never read global preferences. */
export function createLocalizer(locale: () => string): Localizer {
  return (key, ...args) => formatConversationMessage((locale() === "en" ? en : zh)[key], ...args);
}
export const defaultLocalizer = createLocalizer(() => "zh-CN");

export function formatMessage(localize: Localizer, message: BrowserMessage): string {
  if (typeof message === "string") return message;
  const args = message.args?.map((arg) =>
    typeof arg === "number" ? arg : formatMessage(localize, arg)
  );
  return localize(message.key, ...args ?? []);
}

/** The shared renderer and conversation controls use English message text at their host boundary. */
export function createSharedLocalizer(locale: () => string): ConversationLocalizer {
  return (message, ...args) =>
    formatConversationMessage(
      locale() === "en" ? message : chinese?.sharedChinese.get(message) ?? message,
      ...args,
    );
}

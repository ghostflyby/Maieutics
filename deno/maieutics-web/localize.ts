import en from "./locales/en.json" with { type: "json" };
import zh from "./locales/zh-CN.json" with { type: "json" };
import uiEn from "../maieutics-ui/locales/en.json" with { type: "json" };
import uiZh from "../maieutics-ui/locales/zh-CN.json" with { type: "json" };
import outputEn from "../maieutics-output-client/locales/en.json" with { type: "json" };
import outputZh from "../maieutics-output-client/locales/zh-CN.json" with { type: "json" };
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
const chinese: Record<MessageKey, string> = zh;

/** Locale belongs to the caller; components never read global preferences. */
export function createLocalizer(locale: () => string): Localizer {
  return (key, ...args) =>
    formatConversationMessage((locale() === "en" ? en : chinese)[key], ...args);
}
export const defaultLocalizer = createLocalizer(() => "zh-CN");

export function formatMessage(localize: Localizer, message: BrowserMessage): string {
  if (typeof message === "string") return message;
  const args = message.args?.map((arg) =>
    typeof arg === "number" ? arg : formatMessage(localize, arg)
  );
  return localize(message.key, ...args ?? []);
}

const sharedChinese = new Map<string, string>();
function addSharedTranslations(
  source: Record<string, string>,
  translation: Record<string, string>,
) {
  for (const [key, message] of Object.entries(source)) {
    sharedChinese.set(message, translation[key]);
  }
}
addSharedTranslations(uiEn, uiZh);
addSharedTranslations(outputEn, outputZh);

/** The shared renderer and conversation controls use English message text at their host boundary. */
export function createSharedLocalizer(locale: () => string): ConversationLocalizer {
  return (message, ...args) =>
    formatConversationMessage(
      locale() === "en" ? message : sharedChinese.get(message) ?? message,
      ...args,
    );
}

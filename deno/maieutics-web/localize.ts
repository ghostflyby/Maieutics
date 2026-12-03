import en from "./locales/en.json" with { type: "json" };
import uiEn from "../maieutics-ui/locales/en.json" with { type: "json" };
import uiZh from "../maieutics-ui/locales/zh-CN.json" with { type: "json" };
import outputEn from "../maieutics-output-client/locales/en.json" with { type: "json" };
import outputZh from "../maieutics-output-client/locales/zh-CN.json" with { type: "json" };
export type Localizer = (message: string, ...args: readonly (string | number)[]) => string;
export const identity: Localizer = (message, ...args) => interpolate(message, args);
function interpolate(message: string, args: readonly (string | number)[]) {
  return message.replace(
    /\{(\d+)\}/g,
    (all, index) => args[Number(index)] === undefined ? all : String(args[Number(index)]),
  );
}
const english = new Map(Object.entries(en));
const chinese = new Map<string, string>([
  ["Download", "下载"],
  ["Image", "图片"],
  ["Image unavailable", "图片不可用"],
  ["Unavailable or exceeds the presentation budget", "不可用或超过展示上限"],
  [
    "Only the first four referenced objects are presented in this output.",
    "此输出仅展示前四个引用对象。",
  ],
]);
for (const [source, target] of [[uiEn, uiZh], [outputEn, outputZh]]) {
  for (const [key, text] of Object.entries(source)) {
    const translated = (target as Record<string, string>)[key];
    chinese.set(text, translated);
    english.set(translated, text);
  }
}
/** Locale belongs to the caller; components never read global preferences. */
export function createLocalizer(locale: () => string): Localizer {
  return (message, ...args) =>
    interpolate((locale() === "en" ? english : chinese).get(message) ?? message, args);
}

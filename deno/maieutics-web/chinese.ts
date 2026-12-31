import uiEn from "../maieutics-ui/locales/en.json" with { type: "json" };
import uiZh from "../maieutics-ui/locales/zh-CN.json" with { type: "json" };
import outputEn from "../maieutics-output-client/locales/en.json" with { type: "json" };
import outputZh from "../maieutics-output-client/locales/zh-CN.json" with { type: "json" };
export const sharedChinese = new Map<string, string>();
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

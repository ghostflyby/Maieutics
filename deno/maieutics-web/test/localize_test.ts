import { assertEquals, assertMatch } from "@std/assert";
import en from "../locales/en.json" with { type: "json" };
import zh from "../locales/zh-CN.json" with { type: "json" };
import { createLocalizer, formatMessage, loadLocale, type MessageKey } from "../localize.ts";

Deno.test("browser catalogs share semantic keys and positional placeholders", () => {
  const keys = Object.keys(en) as MessageKey[];
  assertEquals(Object.keys(zh).sort(), [...keys].sort());
  const placeholders = (text: string) => text.match(/\{\d+\}/g)?.sort() ?? [];
  for (const key of keys) {
    assertMatch(key, /^[a-z][a-zA-Z0-9]*$/);
    assertEquals(placeholders(zh[key]), placeholders(en[key]), key);
  }
});

Deno.test("browser localization formats keys and renders external messages verbatim", () => {
  const localize = createLocalizer(() => "en");
  assertEquals(localize("queueCount", 2), "Queue 2");
  assertEquals(
    formatMessage(localize, { key: "restoreConnectionFirst" }),
    "Restore the connection first.",
  );
  assertEquals(formatMessage(localize, "restoreConnectionFirst"), "restoreConnectionFirst");
  assertEquals(
    formatMessage(localize, {
      key: "sessionCreatedOutputSetupIncomplete",
      args: [{ key: "requestFailedWithStatus", args: [503] }],
    }),
    "The session was created, but output setup did not complete: The request failed (503).",
  );
});

Deno.test("switching loaded catalogs preserves independent locale selection", async () => {
  const localize = createLocalizer(() => "zh-CN");
  await loadLocale("zh-CN");
  assertEquals(localize("restoreConnectionFirst"), zh.restoreConnectionFirst);
  await loadLocale("en");
  assertEquals(createLocalizer(() => "en")("restoreConnectionFirst"), en.restoreConnectionFirst);
  assertEquals(localize("restoreConnectionFirst"), zh.restoreConnectionFirst);
});

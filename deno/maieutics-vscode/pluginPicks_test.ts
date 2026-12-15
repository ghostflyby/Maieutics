/// <reference lib="deno.ns" />
/** Plugins-surface pick models: ranking, badges, actions, iframe view state. */

import { assertEquals, assertStrictEquals } from "@std/assert";
import { pluginPagePath } from "../maieutics-frontend/pluginPage.ts";
import { type PluginPick, pluginPicks } from "./pluginPicks.ts";
import type { PluginInfo } from "./protocol.ts";

function plugin(overrides: Partial<PluginInfo> = {}): PluginInfo {
  return {
    id: "acme-tools",
    name: "acme-tools",
    approvalState: "Approved",
    form: null,
    formError: null,
    pageUrl: null,
    ...overrides,
  };
}

Deno.test("pluginPicks ranks forms, then pages, then the rest", () => {
  const picks = pluginPicks([
    plugin({ id: "b-plain", name: "b-plain", approvalState: "PendingApproval" }),
    plugin({ id: "z-page", name: "z-page", pageUrl: "http://127.0.0.1:9/t/plugins/z-page/" }),
    plugin({ id: "a-form", name: "a-form", form: { fields: [{ name: "q", type: "text" }] } }),
  ]);
  assertEquals(picks.map((pick) => pick.pluginId), ["a-form", "z-page", "b-plain"]);
});

Deno.test("non-approved plugins carry no action even with form and page", () => {
  const picks = pluginPicks([
    plugin({
      approvalState: "PendingApproval",
      form: { fields: [] },
      pageUrl: `/plugin-ui/acme-tools/123-${"a".repeat(64)}/`,
    }),
  ]);
  assertEquals(picks.length, 1);
  const pick = picks[0] as PluginPick;
  assertEquals(pick.publishForm, false);
  assertEquals(pick.pageUrl, undefined);
  assertEquals(pick.description.includes("pending approval"), true);
});

Deno.test("approved plugins expose their actions", () => {
  const picks = pluginPicks([
    plugin({
      form: { fields: [{ name: "q", type: "text" }] },
      pageUrl: `/plugin-ui/acme-tools/123-${"a".repeat(64)}/`,
    }),
  ]);
  const pick = picks[0] as PluginPick;
  assertEquals(pick.publishForm, true);
  assertEquals(pick.pageUrl, `/plugin-ui/acme-tools/123-${"a".repeat(64)}/`);
});

Deno.test("built-in plugins are approved and labeled as built-in", () => {
  const picks = pluginPicks([plugin({ approvalState: "BuiltIn" })]);
  const pick = picks[0] as PluginPick;
  assertEquals(pick.description.includes("built-in"), true);
  assertEquals(pick.pageUrl, undefined);
});

Deno.test("unknown approval states read as pending", () => {
  const picks = pluginPicks([plugin({ approvalState: "SomethingNew" })]);
  assertEquals((picks[0] as PluginPick).description.includes("pending approval"), true);
});

Deno.test("empty pageUrl is dropped from picks without crashing", () => {
  const picks = pluginPicks([plugin({ pageUrl: "" })]);
  assertStrictEquals((picks[0] as PluginPick).pageUrl, undefined);
});

Deno.test("plugin page links bind the selected identity and never expose grants in pick details", () => {
  const pageUrl = `/plugin-ui/acme/123-${"a".repeat(64)}/`;
  assertEquals(pluginPagePath(pageUrl, "acme"), pageUrl);
  assertEquals(pluginPagePath(pageUrl, "other"), undefined);
  assertEquals(pluginPicks([plugin({ id: "acme", pageUrl })])[0].detail, undefined);
  for (
    const invalid of [
      pageUrl + "../",
      pageUrl + "#x",
      "https://example.com" + pageUrl,
      "//host" + pageUrl,
    ]
  ) {
    assertEquals(pluginPagePath(invalid, "acme"), undefined);
  }
});

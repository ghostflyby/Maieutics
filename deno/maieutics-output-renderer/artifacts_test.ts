import { assertEquals, assertStringIncludes } from "@std/assert";
import { createOutputRenderer } from "./mod.ts";

Deno.test("approved artifact replacements substitute fence blocks without parsing their HTML", async () => {
  using renderer = await createOutputRenderer();
  const source = "Before\n\n```maieutics-artifact-a0\n```\n\nAfter";
  const output = await renderer.render("artifact-test", source, undefined, [
    { key: "a0", html: '<div class="maieutics-artifact"><svg><rect /></svg></div>' },
  ]);
  assertStringIncludes(output.html, '<div class="maieutics-artifact"><svg><rect /></svg></div>');
  assertEquals(output.html.includes("maieutics-artifact-a0"), false);
  assertStringIncludes(output.html, "After");
});

Deno.test("scripted assistant markdown applies approved artifact replacements", async () => {
  using renderer = await createOutputRenderer();
  const source =
    "```maieutics-artifact-a0\n```\n\n<script setup>\nconst value = 1;\n</script>\n\n<p>{{ value }}</p>";
  const output = await renderer.renderAssistant(
    "artifact-script-test",
    source,
    undefined,
    undefined,
    undefined,
    [{ key: "a0", html: '<div class="maieutics-artifact"><svg><rect /></svg></div>' }],
  );
  assertStringIncludes(output.html, "maieutics-artifact");
  assertStringIncludes(output.html, "<rect");
  assertStringIncludes(output.html, "1");
});

Deno.test("nested framework components may import the narrow SDK UI reactive subset", async () => {
  using renderer = await createOutputRenderer();
  const output = await renderer.renderVue(
    "presenter-test",
    `<script setup lang="ts">
import { computed, ref } from "@maieutics/plugin-sdk/ui";
const count = ref(2);
const doubled = computed(() => count.value * 2);
</script>
<template><p>{{ doubled }}</p></template>`,
    "sfc",
  );
  assertStringIncludes(output.html, "4");
});

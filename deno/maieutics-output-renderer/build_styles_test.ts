import { assert } from "@std/assert";
import { parseStyles, readStyles } from "./build_styles.ts";

Deno.test("default-theme CSS is output-scoped, self-contained and within its budget", async () => {
  const css = await readStyles();
  assert(css.length <= 48_000);
  const root = parseStyles(css);
  const declared = new Set<string>();
  const referenced = new Set<string>();
  root.walkRules((rule) => {
    for (const selector of rule.selectors) {
      assert(
        selector.includes(":where(.maieutics-output)"),
        `Styles escaped their output scope: ${selector}`,
      );
    }
  });
  root.walkDecls((decl) => {
    declared.add(decl.prop);
    for (const match of decl.value.matchAll(/var\((--vp-[\w-]+)/g)) referenced.add(match[1]);
  });
  for (const name of referenced) {
    assert(declared.has(name), `Missing upstream content variable: ${name}`);
  }
  assert(
    css.includes(':host-context([data-theme="dark"]) :where(.maieutics-output)'),
    "Missing Web dark theme host-context selector in SSR styles",
  );
  assert(
    css.includes(':host-context([data-theme="high-contrast"]) :where(.maieutics-output)'),
    "Missing Web high-contrast host-context selector in SSR styles",
  );
  assert(
    css.includes(':host-context([data-theme="dark"]) :where(.maieutics-output) .shiki span'),
    "Missing Web dark theme Shiki selector in SSR styles",
  );
  assert(!css.includes("@font-face") && !css.includes("@import"));
});

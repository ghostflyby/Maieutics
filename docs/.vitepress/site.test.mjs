import assert from "node:assert/strict";
import { existsSync, readdirSync, readFileSync } from "node:fs";
import { test } from "node:test";

const base = process.env.DOCS_BASE ?? "/";
const output = new URL("./dist/", import.meta.url);
const read = (path) => readFileSync(new URL(path, output), "utf8");

test("The deployed index addresses the original Markdown for each public route", () => {
  const index = read("llms.txt");
  assert.equal(existsSync(new URL("archive/", output)), false);
  assert.equal(existsSync(new URL("contracts/", output)), false);
  assert.equal(existsSync(new URL("evolution/", output)), false);
  assert.ok(!index.includes("/archive/"));
  assert.ok(!index.includes("/contracts/"));
  assert.ok(!index.includes("/evolution/"));
  const pages = readdirSync(output, { recursive: true }).filter((path) =>
    path.endsWith(".html") && path !== "404.html" && !path.startsWith("plugin-sdk/")
  );
  assert.ok(pages.includes("index.html"));
  assert.equal(existsSync(new URL("actor-and-host-follow-ups.html", output)), false);
  assert.equal(existsSync(new URL("deferred-js-actor-boundaries.html", output)), false);
  assert.equal(existsSync(new URL("agent-hooks-and-loop-governance-follow-ups.html", output)), false);
  for (const page of pages) {
    assert.ok(page === "index.html" || page.startsWith("guides/"), `Unexpected published page: ${page}`);
    const mirror = page.replace(/\.html$/, ".md");
    const source = mirror === "index.md" ? "README.md" : mirror;
    assert.ok(index.includes(`](${base}${mirror})`), mirror);
    assert.equal(read(mirror), readFileSync(new URL("../../" + source, output), "utf8"));
  }
});

test("SDK navigation and the single-file reference cover public exports", () => {
  assert.ok(read("index.html").includes(`href="${base}plugin-sdk/index.html"`));
  assert.ok(read("plugin-sdk/index.html").includes("@maieutics/plugin-sdk"));
  assert.ok(read("llms.txt").includes(`](${base}llms-plugin-sdk.txt)`));
  const bundle = read("llms-plugin-sdk.txt");
  const pkg = JSON.parse(read("../../../deno/maieutics-plugin-sdk/deno.json"));
  for (const key of Object.keys(pkg.exports)) {
    const specifier = pkg.name + key.slice(1);
    assert.ok(bundle.includes(`\n## ${specifier}\n`), specifier);
  }
  assert.match(bundle, /interface McpAdjustServer/);
  assert.doesNotMatch(bundle, /Defined in file:\/\/\//);
});

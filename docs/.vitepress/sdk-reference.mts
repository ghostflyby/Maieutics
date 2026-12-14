import { execFile } from "node:child_process";
import { readFile, writeFile } from "node:fs/promises";
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { promisify } from "node:util";

const run = promisify(execFile);

interface PackageManifest {
  name: string;
  exports: Record<string, string>;
}

interface DocModules {
  nodes: Record<string, { symbols: { name: string }[] }>;
}

const lintLimits = new Map([
  ["missing-explicit-type", 4],
  ["missing-jsdoc", 332],
  ["missing-return-type", 1],
  ["private-type-ref", 47],
]);

function checkDiagnostics(error: unknown) {
  if (!(error instanceof Error) || !("stderr" in error) || typeof error.stderr !== "string") throw error;
  const counts = new Map<string, number>();
  const diagnostics = [...error.stderr.matchAll(/^error\[([^\]]+)\]: (.*)$/gm)];
  const total = error.stderr.match(/Found (\d+) documentation lint errors?\./);
  if (!diagnostics.length || diagnostics.length !== Number(total?.[1])) throw error;
  for (const [, code, message] of diagnostics) {
    const count = (counts.get(code) ?? 0) + 1;
    if (count > (lintLimits.get(code) ?? 0) || message.includes("McpAdjustServer")) {
      throw new Error(`SDK documentation lint failed (${code}): ${message}`);
    }
    counts.set(code, count);
  }
  console.log("SDK documentation diagnostics", Object.fromEntries(counts));
}

export async function buildSdkReference(docsRoot: string, outDir: string) {
  const sdk = resolve(docsRoot, "../deno/maieutics-plugin-sdk");
  const manifest = JSON.parse(await readFile(resolve(sdk, "deno.json"), "utf8")) as PackageManifest;
  const sources = Object.values(manifest.exports);
  const doc = (...args: string[]) =>
    run("deno", ["doc", "--frozen", ...args], {
      cwd: sdk,
      env: { ...process.env, NO_COLOR: "1" },
      maxBuffer: 16 * 1024 * 1024,
    });

  await doc("--lint", ...sources).catch(checkDiagnostics);
  const [{ stdout }] = await Promise.all([
    doc("--json", ...sources),
    doc("--html", "--name", manifest.name, "--output", resolve(outDir, "plugin-sdk"), ...sources),
  ]);
  const { nodes } = JSON.parse(stdout) as DocModules;

  const bundle = [`# ${manifest.name}`, ""];
  for (const [entry, source] of Object.entries(manifest.exports)) {
    const key = pathToFileURL(resolve(sdk, source)).href;
    const allSymbols = nodes[key]?.symbols;
    if (!allSymbols?.length) throw new Error(`Deno doc returned no exports for ${entry}.`);
    const { stdout: document } = await doc(source);
    const specifier = entry === "." ? manifest.name : manifest.name + entry.slice(1);
    const exports = allSymbols.map((symbol) => `\`${symbol.name}\``).join(", ");
    const contract = document.replace(/^Defined in file:\/\/\/.*\n\n/gm, "").trim();
    bundle.push(`## ${specifier}`, "", exports, "", contract, "");
  }
  await writeFile(resolve(outDir, "llms-plugin-sdk.txt"), bundle.join("\n"));
}

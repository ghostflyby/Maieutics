/** Build-time gzip resources for the native host. The raw bundles remain available to offline tests. */
const browser = Deno.args[0] === "browser";
const source = browser ? "dist" : "dist/runtime";
const target = "dist/embedded";
await Deno.mkdir(target, { recursive: true });

for await (const file of Deno.readDir(target)) {
  if (file.isFile && /^[\w-]+\.(?:js|css)\.(?:gz|sha256)$/.test(file.name)) {
    await Deno.remove(target + "/" + file.name);
  }
}

async function pack(name: string, bytes: Uint8Array<ArrayBuffer>) {
  const compressed = new Response(bytes).body?.pipeThrough(new CompressionStream("gzip"));
  if (!compressed) throw new Error("Missing compression stream");
  await Deno.writeFile(`${target}/${name}.gz`, compressed);
}

let html = browser ? await Deno.readTextFile("dist/index.html") : "";
for await (const file of Deno.readDir(source)) {
  if (!file.isFile || !/^[\w-]+\.(?:js|css)$/.test(file.name)) continue;
  const bytes = await Deno.readFile(`${source}/${file.name}`);
  if (browser) {
    const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes)).toHex();
    html = html.replaceAll(`"/ui/${file.name}"`, `"/ui/${file.name}?v=${digest}"`);
    await Deno.writeTextFile(`${target}/${file.name}.sha256`, digest);
  }
  await pack(file.name, bytes);
}
if (browser) await pack("index.html", new TextEncoder().encode(html));

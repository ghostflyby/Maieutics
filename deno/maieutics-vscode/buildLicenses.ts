/** Stage distribution attribution for both native Deno and MSBuild callers. */
const root = new URL("./", import.meta.url);
const target = new URL("dist/licenses/", root);
try {
  await Deno.remove(target, { recursive: true });
} catch (error) {
  if (!(error instanceof Deno.errors.NotFound)) throw error;
}
await Deno.mkdir(target, { recursive: true });
for (const name of ["LICENSE", "NOTICE"]) {
  await Deno.copyFile(
    new URL(`../maieutics-plugin-sdk/actor-runtime/${name}`, root),
    new URL(`actor-runtime.${name}`, target),
  );
}
for await (const entry of Deno.readDir(new URL("licenses/", root))) {
  if (entry.isFile) {
    await Deno.copyFile(new URL(`licenses/${entry.name}`, root), new URL(entry.name, target));
  }
}
await Deno.copyFile(new URL("../../LICENSE", root), new URL("Maieutics.LICENSE", target));

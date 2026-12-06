/** Remove generated module outputs without maintaining a module or artifact filename table. */
for await (const entry of Deno.readDir(new URL("./", import.meta.url))) {
  if (!entry.isDirectory) continue;
  try {
    await Deno.remove(new URL(`${entry.name}/dist/`, import.meta.url), { recursive: true });
  } catch (error) {
    if (!(error instanceof Deno.errors.NotFound)) throw error;
  }
}

await Deno.mkdir(new URL("bundle/", import.meta.url), { recursive: true });
for (
  const [source, target] of [
    ["index.html", "index.html"],
    ["styles.css", "styles.css"],
    ["output.css", "output.css"],
    ["../maieutics-ui/styles.css", "conversation.css"],
  ]
) {
  await Deno.copyFile(
    new URL(source, import.meta.url),
    new URL(`bundle/${target}`, import.meta.url),
  );
}

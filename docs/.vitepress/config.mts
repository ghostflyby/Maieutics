import { access, mkdir, readFile, writeFile } from "node:fs/promises";
import { dirname, resolve } from "node:path";
import { defineConfig } from "vitepress";
import { buildSdkReference } from "./sdk-reference.mts";

export default defineConfig({
  title: "Maieutics",
  description: "Usage guides and Plugin SDK reference for Maieutics.",
  base: process.env.DOCS_BASE ?? "/",
  srcExclude: ["contracts/**", "evolution/**", "!(README).md"],
  rewrites: { "README.md": "index.md" },
  themeConfig: {
    sidebar: [
      { text: "Documentation", link: "/" },
      {
        text: "Runtime guides",
        items: [
          { text: "Deno REPL", link: "/guides/repl" },
          { text: "Interactive terminals", link: "/guides/terminal" },
          { text: "Rendering replies", link: "/guides/rendering" },
          { text: "Workspace resources", link: "/guides/workspace" },
          { text: "Management commands", link: "/guides/commands" },
          { text: "Plugin authoring", link: "/guides/plugin-authoring" },
          { text: "Plugin API reference", link: "/guides/plugin-api" },
        ],
      },
    ],
    nav: [{ text: "Plugin SDK API", link: "/plugin-sdk/index.html", target: "_blank" }],
    socialLinks: [{ icon: "github", link: "https://github.com/ghostflyby/Maieutics" }],
  },
  async buildEnd({ srcDir, outDir, site, pages: routes }) {
    const pages = await Promise.all(routes.map(async (source) => {
      if (source !== "README.md" && !source.startsWith("guides/")) {
        throw new Error(`Design documents are excluded from the site: ${source}`);
      }
      const content = await readFile(resolve(srcDir, source), "utf8");
      const mirror = source === "README.md" ? "index.md" : source;
      const target = resolve(outDir, mirror);
      await access(target.replace(/\.md$/, ".html"));
      await mkdir(dirname(target), { recursive: true });
      await writeFile(target, content);
      const text = content.match(/^# (.+)$/m)?.[1] ?? source;
      return { text, mirror };
    }));
    await buildSdkReference(srcDir, outDir);
    const index = pages.map((page) => `- [${page.text}](${site.base}${page.mirror})`);
    await writeFile(
      resolve(outDir, "llms.txt"),
      [
        "# Maieutics",
        "",
        "> Usage guides and Plugin SDK reference for Maieutics.",
        "",
        "## Documentation",
        "",
        ...index,
        `- [Plugin SDK API](${site.base}llms-plugin-sdk.txt)`,
        "",
      ].join("\n"),
    );
  },
});

import { access, mkdir, readFile, writeFile } from "node:fs/promises";
import { dirname, resolve } from "node:path";
import { defineConfig } from "vitepress";
import { buildSdkReference } from "./sdk-reference.mts";

const docsPages = [
  { text: "GUI Agent Core Roadmap", link: "/gui-agent-roadmap" },
  { text: "Context Compaction and Memory", link: "/context-compaction-and-memory" },
  { text: "Frontend Task and Terminal Surfaces", link: "/frontend-task-and-terminal-surfaces" },
  { text: "Permissions and Sandbox", link: "/permissions-and-sandbox" },
  { text: "Plugin Architecture and Frontend Isolation", link: "/plugin-architecture-and-frontend-isolation" },
  { text: "Actor Runtime and Host Refactoring", link: "/actor-and-host-refactoring" },
  { text: "Model Providers, Built-In Tools and Probing", link: "/providers-tools-and-probing" },
  { text: "Performance, Dependencies and Documentation", link: "/performance-dependencies-and-docs" },
];

export default defineConfig({
  title: "Maieutics",
  description: "Architecture and development documentation for the Maieutics GUI Agent.",
  base: process.env.DOCS_BASE ?? "/",
  srcExclude: ["archive/**"],
  rewrites: { "README.md": "index.md" },
  themeConfig: {
    sidebar: [
      { text: "Documentation", link: "/" },
      {
        text: "Runtime guides",
        items: [
          { text: "Deno REPL", link: "/guides/repl" },
          { text: "Rendering replies", link: "/guides/rendering" },
          { text: "Workspace resources", link: "/guides/workspace" },
          { text: "Management commands", link: "/guides/commands" },
          { text: "Plugin authoring", link: "/guides/plugin-authoring" },
        ],
      },
      { text: "Architecture and Roadmap", items: docsPages },
    ],
    nav: [{ text: "Plugin SDK API", link: "/plugin-sdk/index.html", target: "_blank" }],
    socialLinks: [{ icon: "github", link: "https://github.com/ghostflyby/Maieutics" }],
  },
  async buildEnd({ srcDir, outDir, site, pages: routes }) {
    const pages = await Promise.all(routes.map(async (source) => {
      if (source.startsWith("archive/")) throw new Error("The archive is excluded from the site.");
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
        "> Architecture and development documentation for the Maieutics GUI Agent.",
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

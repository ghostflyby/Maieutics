import { createHighlighterCoreSync, type HighlighterCore } from "shiki/core";
import { createJavaScriptRegexEngine } from "shiki/engine/javascript";
import githubLight from "@shikijs/themes/github-light";
import githubDark from "@shikijs/themes/github-dark";
const grammars = {
  typescript: () => import("@shikijs/langs/typescript"),
  javascript: () => import("@shikijs/langs/javascript"),
  json: () => import("@shikijs/langs/json"),
  python: () => import("@shikijs/langs/python"),
  bash: () => import("@shikijs/langs/bash"),
  csharp: () => import("@shikijs/langs/csharp"),
  cpp: () => import("@shikijs/langs/cpp"),
  c: () => import("@shikijs/langs/c"),
  java: () => import("@shikijs/langs/java"),
  go: () => import("@shikijs/langs/go"),
  rust: () => import("@shikijs/langs/rust"),
  sql: () => import("@shikijs/langs/sql"),
  yaml: () => import("@shikijs/langs/yaml"),
  toml: () => import("@shikijs/langs/toml"),
  html: () => import("@shikijs/langs/html"),
  css: () => import("@shikijs/langs/css"),
  markdown: () => import("@shikijs/langs/markdown"),
  diff: () => import("@shikijs/langs/diff"),
  dockerfile: () => import("@shikijs/langs/dockerfile"),
  xml: () => import("@shikijs/langs/xml"),
  powershell: () => import("@shikijs/langs/powershell"),
  ruby: () => import("@shikijs/langs/ruby"),
  swift: () => import("@shikijs/langs/swift"),
  kotlin: () => import("@shikijs/langs/kotlin"),
};
const languages = new Map<string, keyof typeof grammars>([
  ["typescript", "typescript"],
  ["ts", "typescript"],
  ["javascript", "javascript"],
  ["js", "javascript"],
  ["json", "json"],
  ["python", "python"],
  ["py", "python"],
  ["shellscript", "bash"],
  ["bash", "bash"],
  ["sh", "bash"],
  ["shell", "bash"],
  ["zsh", "bash"],
  ["csharp", "csharp"],
  ["c#", "csharp"],
  ["cs", "csharp"],
  ["regexp", "cpp"],
  ["regex", "cpp"],
  ["c", "c"],
  ["glsl", "cpp"],
  ["sql", "sql"],
  ["cpp-macro", "cpp"],
  ["cpp", "cpp"],
  ["c++", "cpp"],
  ["java", "java"],
  ["go", "go"],
  ["rust", "rust"],
  ["rs", "rust"],
  ["yaml", "yaml"],
  ["yml", "yaml"],
  ["toml", "toml"],
  ["css", "css"],
  ["html", "html"],
  ["markdown", "markdown"],
  ["md", "markdown"],
  ["diff", "diff"],
  ["docker", "dockerfile"],
  ["dockerfile", "dockerfile"],
  ["xml", "xml"],
  ["powershell", "powershell"],
  ["ps", "powershell"],
  ["ps1", "powershell"],
  ["haml", "ruby"],
  ["jsx", "ruby"],
  ["tsx", "ruby"],
  ["graphql", "ruby"],
  ["gql", "ruby"],
  ["lua", "ruby"],
  ["ruby", "ruby"],
  ["rb", "ruby"],
  ["swift", "swift"],
  ["kotlin", "kotlin"],
  ["kt", "kotlin"],
  ["kts", "kotlin"],
]);
export function createFenceHighlighter(): HighlighterCore {
  return createHighlighterCoreSync({
    themes: [githubLight, githubDark],
    langs: [],
    engine: createJavaScriptRegexEngine(),
  });
}

export async function loadGrammars(core: HighlighterCore, source: string, signal: AbortSignal) {
  const requested = new Set<keyof typeof grammars>();
  const loaded = new Set(core.getLoadedLanguages());
  for (const match of source.matchAll(/(?:~~~+|```+)[ \t]*(?:\[[^\]]*\][ \t]*)?([\w+#-]+)/g)) {
    const language = match[1].toLowerCase();
    const name = languages.get(language);
    if (name && !loaded.has(language)) requested.add(name);
  }
  for (const name of requested) {
    const grammar = await grammars[name]();
    signal.throwIfAborted();
    core.loadLanguageSync(grammar.default);
  }
}

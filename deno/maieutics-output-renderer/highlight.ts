import { createHighlighterCoreSync, type HighlighterCore } from "shiki/core";
import { createJavaScriptRegexEngine } from "shiki/engine/javascript";
import typescript from "@shikijs/langs/typescript";
import javascript from "@shikijs/langs/javascript";
import json from "@shikijs/langs/json";
import python from "@shikijs/langs/python";
import bash from "@shikijs/langs/bash";
import csharp from "@shikijs/langs/csharp";
import cpp from "@shikijs/langs/cpp";
import c from "@shikijs/langs/c";
import java from "@shikijs/langs/java";
import go from "@shikijs/langs/go";
import rust from "@shikijs/langs/rust";
import sql from "@shikijs/langs/sql";
import yamlLanguage from "@shikijs/langs/yaml";
import toml from "@shikijs/langs/toml";
import html from "@shikijs/langs/html";
import css from "@shikijs/langs/css";
import markdown from "@shikijs/langs/markdown";
import diff from "@shikijs/langs/diff";
import dockerfile from "@shikijs/langs/dockerfile";
import xml from "@shikijs/langs/xml";
import powershell from "@shikijs/langs/powershell";
import ruby from "@shikijs/langs/ruby";
import swift from "@shikijs/langs/swift";
import kotlin from "@shikijs/langs/kotlin";
import githubLight from "@shikijs/themes/github-light";
import githubDark from "@shikijs/themes/github-dark";
const grammars = [
  typescript,
  javascript,
  json,
  python,
  bash,
  csharp,
  cpp,
  c,
  java,
  go,
  rust,
  sql,
  yamlLanguage,
  toml,
  html,
  css,
  markdown,
  diff,
  dockerfile,
  xml,
  powershell,
  ruby,
  swift,
  kotlin,
];
export function createFenceHighlighter(): HighlighterCore {
  return createHighlighterCoreSync({
    themes: [githubLight, githubDark],
    langs: [],
    engine: createJavaScriptRegexEngine(),
  });
}

export function loadGrammar(core: HighlighterCore, language: string): HighlighterCore {
  if (!core.getLoadedLanguages().includes(language)) {
    const grammar = grammars.find((group) =>
      group.some((entry) => entry.name === language || entry.aliases?.includes(language))
    );
    if (grammar) core.loadLanguageSync(grammar);
  }
  return core;
}

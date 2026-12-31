// @deno-types="@types/markdown-it"
import type MarkdownIt from "markdown-it";
import { RenderCache } from "./renderCache.ts";
import { reportDiagnostic } from "./diagnostics.ts";
import { installMathSyntax } from "./vendor/markdown-it-mathjax3/syntax.ts";

/** Install the delimiter rules without loading the compiler for plain text. */
export function installMath(
  md: MarkdownIt,
  compile: (source: string, display: boolean) => string,
): void {
  const cache = new RenderCache(512);
  installMathSyntax(md);
  md.core.ruler.after("inline", "maieutics_math_locations", (state) => {
    for (const token of state.tokens) {
      for (const child of token.children ?? []) {
        if (child.type === "math_inline") child.map = token.map;
      }
    }
  });
  for (const type of ["math_inline", "math_block"]) {
    md.renderer.rules[type] = (tokens, index, _options, env) => {
      const token = tokens[index];
      const block = type === "math_block";
      const tag = block ? "div" : "span";
      const wrap = (html: string) =>
        `<${tag}${env.vueMarkdown ? " v-pre" : ""} class="math-${
          block ? "block" : "inline"
        }">${html}</${tag}>`;
      const fallback = () =>
        wrap(
          md.utils.escapeHtml(
            `${block ? "$$" : "$"}${token.content}${
              block && !token.meta?.closed ? "" : block ? "$$" : "$"
            }`,
          ),
        );
      if (block && !token.meta?.closed) return fallback();
      env.mathCount = (env.mathCount ?? 0) + 1;
      if (env.mathCount > 128 || token.content.length > 4096) {
        reportDiagnostic(env, {
          code: "math_limit",
          line: (env.sourceLineOffset ?? 0) + (token.map?.[0] ?? 0) + 1,
          column: 1,
        });
        return fallback();
      }
      try {
        const key = (block ? "B:" : "I:") + token.content;
        let html = cache.get(key);
        if (html === undefined) {
          html = compile(token.content, block);
          cache.set(key, html);
        }
        return wrap(html);
      } catch {
        reportDiagnostic(env, {
          code: "math_invalid",
          line: (env.sourceLineOffset ?? 0) + (token.map?.[0] ?? 0) + 1,
          column: 1,
        });
        return fallback();
      }
    };
  }
}

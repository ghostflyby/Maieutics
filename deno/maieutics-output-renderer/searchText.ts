// @deno-types="@types/markdown-it"
import type MarkdownIt from "markdown-it";
import type Token from "markdown-it/lib/token.mjs";

const inlineTextTokens = new Set([
  "text",
  "text_special",
  "code_inline",
  "maieutics_value",
  "math_inline",
]);
const blockTextTokens = new Set(["fence", "code_block", "math_block"]);
const breakTokens = new Set(["softbreak", "hardbreak"]);

function collectSearchText(
  md: MarkdownIt,
  tokens: readonly Token[],
  env: Record<string, unknown>,
): string {
  const parts: string[] = [];
  const append = (value: string) => {
    if (value.length > 0) parts.push(value);
  };
  const stack: { tokens: readonly Token[]; index: number }[] = [{ tokens, index: 0 }];
  while (stack.length > 0) {
    const frame = stack[stack.length - 1];
    if (frame.index >= frame.tokens.length) {
      stack.pop();
      continue;
    }
    const token = frame.tokens[frame.index++];
    if (token.type === "image") continue;
    if (token.type === "inline") {
      const children = token.children ?? md.parseInline(token.content, env);
      if (children.length > 0) stack.push({ tokens: children, index: 0 });
      continue;
    }
    if (token.children) {
      stack.push({ tokens: token.children, index: 0 });
      continue;
    }
    if (token.type === "html_inline" || token.type === "html_block") continue;
    if (breakTokens.has(token.type)) {
      append("\n");
      continue;
    }
    if (inlineTextTokens.has(token.type) || blockTextTokens.has(token.type)) {
      append(token.content);
    }
    if (token.block) append("\n");
  }
  return parts.join("").replace(/\n{2,}/g, "\n").replace(/^\n+|\n+$/g, "");
}

/** Projects Markdown to the text nodes produced by the shared Markdown-it parser. */
export function projectSearchText(
  md: MarkdownIt,
  source: string,
  env: Record<string, unknown> = {},
): string {
  return collectSearchText(md, md.parse(source, env), env);
}

/** Projects an inline-only Markdown fragment with the same token rules. */
export function projectSearchTextInline(
  md: MarkdownIt,
  source: string,
  env: Record<string, unknown> = {},
): string {
  return collectSearchText(md, md.parseInline(source, env), env);
}

/** Removes a sealed frontmatter block before tokenization, matching the renderer's source selection. */
export function stripSealedFrontmatter(source: string): string {
  const opening = /^(?:\uFEFF)?---(?:[ \t]*([A-Za-z][\w-]*))?[ \t]*(?:\r?\n|$)/.exec(source);
  if (!opening) return source;
  if (opening[1] && !["yaml", "yml", "json"].includes(opening[1])) return source;
  const rest = source.slice(opening[0].length);
  const closing = /^(?:---|\.\.\.)[ \t]*\r?$/m.exec(rest);
  if (!closing) return source;
  return rest.slice(closing.index + closing[0].length).replace(/^\r?\n/, "");
}

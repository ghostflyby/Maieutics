// @deno-types="@types/markdown-it"
import MarkdownIt from "markdown-it";
import type { HighlighterCore } from "shiki/core";
import yaml from "js-yaml";
import grayMatter from "gray-matter";
import { componentPlugin } from "@mdit-vue/plugin-component";
import { sfcPlugin } from "@mdit-vue/plugin-sfc";
import type { CompiledVueComponent } from "./vueComponent.ts";
import { VueComponentError } from "./vueError.ts";
import type { ReplyOnceContext, SsrActorAccess, VueWorkerPool } from "./vueSsr.ts";
import { installCodeFences } from "./codeFences.ts";
import { installDiagnostics, type RenderDiagnostic } from "./diagnostics.ts";
import { installMath } from "./math.ts";
import { RenderCache } from "./renderCache.ts";
import { installCodeGroups } from "./codeGroups.ts";
import { installContentPlugins } from "./contentPlugins.ts";
import { installInterpolation, type TemplateEnvironment } from "./interpolation.ts";
import { captureTemplate, type TemplateContext, type TemplateResult } from "./template.ts";
import { MaximumSearchTextItemBytes, projectSearchText } from "./searchText.ts";

/** A complete derived presentation, independent of the frontend transport. */
export interface ArtifactReplacement {
  readonly key: string;
  readonly html: string;
}

export interface RenderedOutput {
  readonly documentId: string;
  readonly html: string;
  readonly headings: readonly RenderedHeading[];
  readonly expressions?: readonly TemplateResult[];
  readonly vue?: CompiledVueComponent;
  readonly renderedSource?: string;
  readonly diagnostics?: readonly RenderDiagnostic[];
  readonly replyOnceExecuted?: readonly string[];
}

/** Heading metadata collected by the same plugin family as VitePress. */
export interface RenderedHeading {
  readonly level: number;
  readonly title: string;
  readonly slug: string;
  readonly children: readonly RenderedHeading[];
}

/** An explicitly owned highlighter and Markdown pipeline. */
export interface OutputRenderer extends Disposable {
  render(
    documentId: string,
    source: string,
    signal?: AbortSignal,
    artifacts?: readonly ArtifactReplacement[],
  ): Promise<RenderedOutput>;
  projectSearchText(source: string, signal?: AbortSignal): Promise<string>;
  renderTemplate(
    documentId: string,
    source: string,
    context: TemplateContext,
    signal?: AbortSignal,
  ): Promise<RenderedOutput>;
  renderAssistant(
    documentId: string,
    source: string,
    signal?: AbortSignal,
    progressive?: { compileOnly: boolean },
    reply?: ReplyOnceContext,
    artifacts?: readonly ArtifactReplacement[],
  ): Promise<RenderedOutput>;
  renderVue(
    documentId: string,
    source: string,
    format: "markdown" | "sfc",
    signal?: AbortSignal,
    actor?: SsrActorAccess,
    reply?: ReplyOnceContext,
  ): Promise<RenderedOutput>;
}

/** Recoverable failure at the content rendering boundary. */
export class OutputRenderingError extends Error {
  constructor(
    readonly code:
      | "invalid_document_id"
      | "source_too_large"
      | "output_too_large"
      | "disposed"
      | "invalid_frontmatter",
  ) {
    super(`Output rendering failed: ${code}.`);
    this.name = "OutputRenderingError";
  }
}

/** Source is measured in UTF-16 code units, matching the frontend text limits. */
export const MaximumSourceCharacters = 200_000;
/** Generated HTML is bounded independently of source and syntax highlighting expansion. */
export const MaximumHtmlCharacters = 4_000_000;

/**
 * Creates offline rendering primitives from VitePress's underlying ecosystem.
 * Raw HTML remains text; ordinary Markdown leaves expressions literal. The explicit template method
 * interprets only data expressions. Explicit live Vue output compiles complete components and runs
 * SSR in owned permissionless workers. File includes and external imports are unavailable.
 * Each renderer owns its parser and highlighter and must be disposed by its caller.
 */
export async function createOutputRenderer(): Promise<OutputRenderer> {
  let highlighter: HighlighterCore | undefined;
  let compileMath: typeof import("./mathCompiler.ts").compileMath | undefined;
  let diagram: typeof import("./mermaid.ts").renderMermaid | undefined;
  const componentLifetime = new AbortController();
  async function prepareFeatures(source: string, signal?: AbortSignal) {
    if (!compileMath && source.includes("$")) {
      compileMath = (await import("./mathCompiler.ts")).compileMath;
    }
    if (source.includes("```") || source.includes("~~~")) {
      if (!diagram && /(?:```+|~~~+)[ \t]*(?:\[[^\]]*\][ \t]*)?mermaid\b/i.test(source)) {
        diagram = (await import("./mermaid.ts")).renderMermaid;
      }
      const module = await import("./highlight.ts");
      signal?.throwIfAborted();
      if (disposed) throw new OutputRenderingError("disposed");
      highlighter ??= module.createFenceHighlighter();
      await module.loadGrammars(highlighter, source, componentLifetime.signal);
    }
  }
  function forFence() {
    if (!highlighter) throw new OutputRenderingError("disposed");
    return highlighter;
  }
  let disposed = false;
  try {
    // Reuse upstream framing with a non-executable, JSON-shaped YAML schema.
    const parseMetadata = (source: string, json = false): Record<string, unknown> => {
      if (source.length > 16_000) throw new OutputRenderingError("invalid_frontmatter");
      try {
        const value =
          (json ? JSON.parse(source) : yaml.safeLoad(source, { schema: yaml.JSON_SCHEMA })) ?? {};
        if (typeof value !== "object" || value === null || Array.isArray(value)) {
          throw new Error();
        }
        return captureTemplate({
          version: 1,
          bindings: [{ name: "$frontmatter", state: "ready", value }],
        }).bindings[0].value as Record<string, unknown>;
      } catch {
        throw new OutputRenderingError("invalid_frontmatter");
      }
    };
    const rejectMetadata = () => {
      throw new OutputRenderingError("invalid_frontmatter");
    };
    const grayMatterOptions = {
      engines: {
        yaml: (source: string) => parseMetadata(source),
        yml: (source: string) => parseMetadata(source),
        json: (source: string) => parseMetadata(source, true),
        js: rejectMetadata,
        javascript: rejectMetadata,
        coffee: rejectMetadata,
        coffeescript: rejectMetadata,
      },
    };
    const prepareMarkdown = (source: string, env: Record<string, unknown>): string => {
      env.originalSource = source;
      const opening = /^(?:\uFEFF)?---(?:[ \t]*([A-Za-z][\w-]*))?[ \t]*(?:\r?\n|$)/.exec(source);
      if (!opening) return source;
      if (opening[1] && !["yaml", "yml", "json"].includes(opening[1])) {
        throw new OutputRenderingError("invalid_frontmatter");
      }
      if (!/^(?:---|\.\.\.)[ \t]*\r?$/m.test(source.slice(opening[0].length))) {
        env.unsealedFrontmatter = true;
        return source;
      }
      const { data, content, excerpt } = grayMatter(source, grayMatterOptions);
      env.content = content;
      const existing = typeof env.frontmatter === "object" && env.frontmatter !== null
        ? env.frontmatter as Record<string, unknown>
        : {};
      env.frontmatter = { ...existing, ...data };
      env.excerpt = excerpt;
      return content;
    };
    const highlightCache = new RenderCache(256);
    const diagramCache = new RenderCache(64);
    const mathCache = new RenderCache(512);
    const markdown = (html: boolean) => {
      const md = new MarkdownIt({
        html,
        linkify: true,
      });
      const render = md.render.bind(md);
      md.render = (source, env = {}) => {
        return render(prepareMarkdown(source, env), env);
      };
      installCodeFences(
        md,
        forFence,
        (source, env, cache) => diagram?.(source, env, cache),
        highlightCache,
        diagramCache,
      );
      installCodeGroups(md);
      installMath(md, (source, block) => {
        if (!compileMath) throw new Error("math_unavailable");
        return compileMath(source, block);
      }, mathCache);
      installDiagnostics(md);
      const validateLink = md.validateLink;
      md.validateLink = (url) => {
        const scheme = /^([a-z][a-z\d+.-]*):/i.exec(url)?.[1].toLowerCase();
        return validateLink(url) && (scheme === undefined ||
          ["http", "https", "mailto", "workspace", "task", "skill", "mcp"].includes(scheme));
      };
      md.linkify.set({ fuzzyLink: false });
      {
        md.core.ruler.before("block", "maieutics-frontmatter", (state) => {
          state.env.vueMarkdown = html;
          const binding = {
            name: "$frontmatter",
            ...(state.env.unsealedFrontmatter
              ? { state: "pending" as const }
              : { state: "ready" as const, value: state.env.frontmatter ?? {} }),
          };
          if (!state.env.unsealedFrontmatter) {
            state.env.frontmatterTemplate = {
              context: { version: 1, bindings: [binding], sourceSealed: true },
              expressions: [],
            };
          }
          if (state.env.template) {
            const context = state.env.template.context;
            state.env.template.context = {
              ...context,
              bindings: [
                ...context.bindings.filter((item: { name: string }) =>
                  item.name !== "$frontmatter"
                ),
                binding,
              ],
            };
          }
        });
      }
      installInterpolation(md);
      installContentPlugins(md);

      if (html) {
        md.use(componentPlugin).use(sfcPlugin);
        md.core.ruler.after("block", "maieutics-script-source", (state) => {
          const script = state.tokens.find((token) =>
            token.type === "html_block" &&
            token.level === 0 && /^\s*<script(?:\s|>)/i.test(token.content)
          );
          state.env.authoredScript = script !== undefined;
          const original = state.env.originalSource ?? state.src;
          state.env.scriptLine =
            original.slice(0, original.length - state.src.length).split("\n").length +
            (script?.map?.[0] ?? 0);
        });
        const htmlBlock = md.renderer.rules.html_block;
        md.renderer.rules.html_block = (tokens, index, options, env, renderer) => {
          const token = tokens[index];
          if (token.level > 0 && /^\s*<(?:script|style)(?:\s|>)/i.test(token.content)) {
            return `<pre v-pre>${md.utils.escapeHtml(token.content)}</pre>`;
          }
          return htmlBlock?.(tokens, index, options, env, renderer) ?? "";
        };
        const fence = md.renderer.rules.fence;
        md.renderer.rules.fence = (...args) => `<div v-pre>${fence?.(...args) ?? ""}</div>`;
        const inline = md.renderer.rules.code_inline;
        md.renderer.rules.code_inline = (tokens, index, options, env, renderer) =>
          `<span v-pre>${inline?.(tokens, index, options, env, renderer) ?? ""}</span>`;
      }
      return md;
    };
    const md = markdown(false);
    const vueMd = markdown(true);

    let workers: VueWorkerPool | undefined;
    const workerPool = async () => {
      const { VueWorkerPool } = await import("./vueSsr.ts");
      componentLifetime.signal.throwIfAborted();
      return workers ??= new VueWorkerPool();
    };
    const render = async (
      documentId: string,
      source: string,
      signal?: AbortSignal,
      template?: TemplateEnvironment,
      artifacts?: readonly ArtifactReplacement[],
    ): Promise<RenderedOutput> => {
      signal?.throwIfAborted();
      if (disposed) throw new OutputRenderingError("disposed");
      if (!/^[a-z][a-z\d_-]{0,63}$/i.test(documentId)) {
        throw new OutputRenderingError("invalid_document_id");
      }
      if (source.length > MaximumSourceCharacters) {
        throw new OutputRenderingError("source_too_large");
      }
      // All parser state is per call. A later link definition reparses earlier references.
      const env: {
        documentId: string;
        headers?: RenderedHeading[];
        diagnostics?: RenderDiagnostic[];
        template?: TemplateEnvironment;
        artifacts?: ReadonlyMap<string, string>;
      } = {
        documentId,
        template,
        ...(artifacts === undefined
          ? {}
          : { artifacts: new Map(artifacts.map((item) => [item.key, item.html])) }),
      };
      await prepareFeatures(source, signal);
      signal?.throwIfAborted();
      if (disposed) throw new OutputRenderingError("disposed");
      const body = md.render(source, env);
      if (body.length > MaximumHtmlCharacters) throw new OutputRenderingError("output_too_large");
      const html =
        `<div class="maieutics-output vp-doc" data-document="${documentId}">${body}</div>`;
      signal?.throwIfAborted();
      if (disposed) throw new OutputRenderingError("disposed");
      if (html.length > MaximumHtmlCharacters) throw new OutputRenderingError("output_too_large");
      const scopeHeadings = (headings: readonly RenderedHeading[]): RenderedHeading[] =>
        headings.map((heading) => ({
          level: heading.level,
          title: heading.title,
          slug: heading.slug,
          children: scopeHeadings(heading.children),
        }));
      return {
        documentId,
        html,
        diagnostics: env.diagnostics,
        headings: scopeHeadings(env.headers ?? []),
        ...(template ? { expressions: template.expressions } : {}),
      };
    };
    const failedPrefixes = new Map<string, { source: string; offsets: Set<number> }>();
    const prepareVueMarkdown = async (
      documentId: string,
      source: string,
      signal?: AbortSignal,
      artifacts?: readonly ArtifactReplacement[],
    ) => {
      await prepareFeatures(source, signal);
      signal?.throwIfAborted();
      if (disposed) throw new OutputRenderingError("disposed");
      const env: {
        documentId: string;
        authoredScript?: boolean;
        scriptLine?: number;
        diagnostics?: RenderDiagnostic[];
        unsealedFrontmatter?: boolean;
        frontmatter?: Record<string, unknown>;
        artifacts?: ReadonlyMap<string, string>;
        sfcBlocks?: { scripts: { content: string }[]; styles: { content: string }[] };
      } = {
        documentId,
        ...(artifacts === undefined
          ? {}
          : { artifacts: new Map(artifacts.map((item) => [item.key, item.html])) }),
      };
      const body = vueMd.render(source, env);
      if (body.length > MaximumHtmlCharacters) throw new OutputRenderingError("output_too_large");
      return {
        diagnostics: env.diagnostics,
        frontmatter: env.frontmatter ?? {},
        scripted: env.authoredScript === true,
        scriptLine: env.scriptLine ?? 1,
        unsealedFrontmatter: env.unsealedFrontmatter === true,
        source: `<template><div class="maieutics-output vp-doc">${body}</div></template>\n${
          env.sfcBlocks?.scripts.map((block) => block.content).join("\n") ?? ""
        }\n${env.sfcBlocks?.styles.map((block) => block.content).join("\n") ?? ""}`,
      };
    };
    const compileLocated = async (
      documentId: string,
      source: string,
      frontmatter?: Record<string, unknown>,
      progressive = false,
      line = 1,
    ) => {
      try {
        const { compileVueComponent } = await import("./vueComponent.ts");
        componentLifetime.signal.throwIfAborted();
        return compileVueComponent(documentId, source, frontmatter, progressive);
      } catch (error) {
        if (error instanceof VueComponentError) {
          throw new VueComponentError(error.code, [{
            code: "component_compile_failed",
            line,
            column: 1,
          }]);
        }
        throw error;
      }
    };
    const renderVue = async (
      documentId: string,
      source: string,
      format: "markdown" | "sfc",
      signal?: AbortSignal,
      actor?: SsrActorAccess,
      reply?: ReplyOnceContext,
      prepared?: string,
      frontmatter?: Record<string, unknown>,
      diagnostics?: RenderDiagnostic[],
      scriptLine?: number,
      artifacts?: readonly ArtifactReplacement[],
    ): Promise<RenderedOutput> => {
      signal?.throwIfAborted();
      if (disposed) throw new OutputRenderingError("disposed");
      if (!/^[a-z][a-z\d_-]{0,63}$/i.test(documentId) || source.length > MaximumSourceCharacters) {
        throw new VueComponentError("invalid_component");
      }
      const markdown = format === "markdown" && prepared === undefined
        ? await prepareVueMarkdown(documentId, source, signal, artifacts)
        : undefined;
      const sfc = prepared ?? markdown?.source ?? source;
      const component = await compileLocated(
        documentId,
        sfc,
        frontmatter ?? markdown?.frontmatter,
        false,
        scriptLine ?? markdown?.scriptLine ?? 1,
      );
      const active = signal
        ? AbortSignal.any([signal, componentLifetime.signal])
        : componentLifetime.signal;
      const result = await (await workerPool()).renderDetailed(component, reply, active, actor);
      signal?.throwIfAborted();
      if (disposed) throw new OutputRenderingError("disposed");
      return {
        documentId,
        html: result.html,
        headings: [],
        vue: component,
        diagnostics: diagnostics ?? markdown?.diagnostics,
        ...(result.replyOnceExecuted.length ? { replyOnceExecuted: result.replyOnceExecuted } : {}),
      };
    };
    return await Promise.resolve<OutputRenderer>({
      render(documentId, source, signal, artifacts) {
        return render(documentId, source, signal, undefined, artifacts);
      },
      projectSearchText(source, signal) {
        return Promise.resolve().then(() => {
          signal?.throwIfAborted();
          if (disposed) throw new OutputRenderingError("disposed");
          if (source.length > MaximumSourceCharacters) {
            throw new OutputRenderingError("source_too_large");
          }
          const env: Record<string, unknown> = { documentId: "search-text" };
          const text = projectSearchText(md, prepareMarkdown(source, env), env);
          if (new TextEncoder().encode(text).byteLength > MaximumSearchTextItemBytes) {
            throw new OutputRenderingError("output_too_large");
          }
          return text;
        });
      },
      async renderTemplate(documentId, source, context, signal) {
        return await render(documentId, source, signal, {
          context: captureTemplate(context),
          expressions: [],
        });
      },
      renderVue,
      async renderAssistant(documentId, source, signal, progressive, reply, artifacts) {
        if (progressive) {
          signal?.throwIfAborted();
          if (disposed) throw new OutputRenderingError("disposed");
          if (
            !/^[a-z][a-z\d_-]{0,63}$/i.test(documentId) || source.length > MaximumSourceCharacters
          ) throw new VueComponentError("invalid_component");
          if (!/<script(?:\s|>)/i.test(source)) {
            return await render(documentId, source, signal, undefined, artifacts);
          }
          const memoize = !artifacts?.length && source.length <= 128 * 1024;
          const previous = memoize ? failedPrefixes.get(documentId) : undefined;
          const failed = new Set<number>();
          let candidate = source;
          for (let attempt = 0; attempt < 16; attempt++) {
            const boundary = candidate.lastIndexOf("\n\n");
            if (
              boundary >= 0 && previous?.offsets.has(candidate.length) &&
              previous.source.startsWith(candidate)
            ) {
              failed.add(candidate.length);
              candidate = candidate.slice(0, boundary);
              continue;
            }
            let component: CompiledVueComponent | undefined;
            let diagnostics: RenderDiagnostic[] | undefined;
            try {
              const prepared = await prepareVueMarkdown(documentId, candidate, signal, artifacts);
              diagnostics = prepared.diagnostics;
              if (!prepared.scripted) {
                return await render(documentId, source, signal, undefined, artifacts);
              }
              if (prepared.unsealedFrontmatter) {
                throw new VueComponentError("invalid_component");
              }
              // One closed setup module owns all later template bindings.
              component = await compileLocated(
                documentId,
                prepared.source,
                prepared.frontmatter,
                true,
                prepared.scriptLine,
              );
            } catch (error) {
              if (!(error instanceof VueComponentError)) throw error;
              if (boundary < 0) throw error;
              if (memoize && !disposed) {
                failed.add(candidate.length);
                failedPrefixes.delete(documentId);
                if (failedPrefixes.size === 4) {
                  const oldest = failedPrefixes.keys().next().value;
                  if (oldest !== undefined) failedPrefixes.delete(oldest);
                }
                failedPrefixes.set(documentId, { source, offsets: failed });
              }
              candidate = candidate.slice(0, boundary);
              continue;
            }
            const result = progressive.compileOnly
              ? undefined
              : await (await workerPool()).renderDetailed(
                component,
                reply,
                signal
                  ? AbortSignal.any([signal, componentLifetime.signal])
                  : componentLifetime.signal,
              );
            return {
              documentId,
              html: result?.html ?? "",
              headings: [],
              renderedSource: candidate,
              diagnostics,
              vue: progressive.compileOnly ? { ...component, code: "" } : component,
              ...(result?.replyOnceExecuted.length
                ? { replyOnceExecuted: result.replyOnceExecuted }
                : {}),
            };
          }
          throw new VueComponentError("invalid_component");
        }
        signal?.throwIfAborted();
        if (disposed) throw new OutputRenderingError("disposed");
        if (!/^[a-z][a-z\d_-]{0,63}$/i.test(documentId)) {
          throw new OutputRenderingError("invalid_document_id");
        }
        if (source.length > MaximumSourceCharacters) {
          throw new OutputRenderingError("source_too_large");
        }
        // The public SFC/component plugins see source after frontmatter removal. Their parser
        // distinguishes top-level scripts from fenced, escaped, inline and quoted examples.
        if (!/<script(?:\s|>)/i.test(source)) {
          return await render(documentId, source, signal, undefined, artifacts);
        }
        const prepared = await prepareVueMarkdown(documentId, source, signal, artifacts);
        if (prepared.unsealedFrontmatter) throw new OutputRenderingError("invalid_frontmatter");
        return prepared.scripted
          ? await renderVue(
            documentId,
            source,
            "markdown",
            signal,
            undefined,
            reply,
            prepared.source,
            prepared.frontmatter,
            prepared.diagnostics,
            prepared.scriptLine,
            artifacts,
          )
          : await render(documentId, source, signal, undefined, artifacts);
      },
      [Symbol.dispose]() {
        if (disposed) return;
        disposed = true;
        failedPrefixes.clear();
        componentLifetime.abort();
        workers?.[Symbol.dispose]();
        highlighter?.dispose();
      },
    });
  } catch (error) {
    highlighter?.dispose();
    throw error;
  }
}

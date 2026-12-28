import { VueComponentError } from "./vueComponent.ts";
import { captureTemplate, TemplateInputError } from "./template.ts";
import { timingSafeEqual } from "node:crypto";
import { type OutputRenderer, OutputRenderingError } from "./mod.ts";
import { MaximumSourceCharacters } from "./renderer.ts";
import { MaximumSearchTextItemBytes, MaximumSearchTextResponseBytes } from "./searchText.ts";
import type { SsrActorAccess } from "./vueSsr.ts";
import {
  actorErrorFromPayload,
  ActorResultDecodingError,
  type ActorResultGraph,
} from "../maieutics-plugin-sdk/actor_result.ts";
import {
  ACTOR_CALL_CONTENT_TYPE,
  ACTOR_CALL_WIRE_TYPE,
  ACTOR_RESULT_CONTENT_TYPE,
  ACTOR_RESULT_WIRE_TYPE,
  ACTOR_WIRE_VERSION,
  decodeActorWireFrame,
  encodeActorWireFrame,
} from "../maieutics-plugin-sdk/actor_wire.ts";

export const MaximumRequestBytes = 2 * 1024 * 1024;
const searchTextEncoder = new TextEncoder();

export interface RendererHostAccess {
  readonly actorBaseUrl: string;
  readonly hostToken: string;
  readonly fetch?: typeof globalThis.fetch;
}

/** Authenticated, request/reply rendering API for the supervised internal child. */
export function createRenderHandler(
  renderer: OutputRenderer,
  credential: string,
  hostAccess?: RendererHostAccess,
) {
  const expected = new TextEncoder().encode(`Bearer ${credential}`);
  return async (request: Request): Promise<Response> => {
    const supplied = new TextEncoder().encode(request.headers.get("authorization") ?? "");
    if (supplied.length !== expected.length || !timingSafeEqual(expected, supplied)) {
      return Response.json({ code: "unauthorized" }, { status: 401 });
    }
    const path = new URL(request.url).pathname;
    if (
      !["/v1/markdown", "/v1/template", "/v1/vue", "/v1/assistant", "/v1/search-text"]
        .includes(path) ||
      request.method !== "POST"
    ) {
      return Response.json({ code: "not_found" }, { status: 404 });
    }
    try {
      const reader = request.body?.getReader();
      if (reader === undefined) return Response.json({ code: "invalid_request" }, { status: 400 });
      const chunks: Uint8Array[] = [];
      let length = 0;
      try {
        while (true) {
          request.signal.throwIfAborted();
          const { done, value } = await reader.read();
          if (done) break;
          length += value.length;
          if (length > MaximumRequestBytes) {
            await reader.cancel();
            return Response.json({ code: "request_too_large" }, { status: 413 });
          }
          chunks.push(value);
        }
      } finally {
        reader.releaseLock();
      }
      const bytes = new Uint8Array(length);
      let offset = 0;
      for (const chunk of chunks) {
        bytes.set(chunk, offset);
        offset += chunk.length;
      }
      const value: unknown = JSON.parse(new TextDecoder().decode(bytes));
      if (typeof value !== "object" || value === null) throw new SyntaxError();
      const body = value as Record<string, unknown>;
      if (path === "/v1/search-text") {
        const sources = body.sources;
        if (
          body.version !== 1 || !Array.isArray(sources) || sources.length > 64 ||
          sources.some((source) => typeof source !== "string") ||
          sources.reduce<number>(
              (total, source) => total + (typeof source === "string" ? source.length : 0),
              0,
            ) > 500_000
        ) return Response.json({ code: "invalid_request" }, { status: 400 });
        type ProjectionResult =
          | { kind: "projected"; text: string }
          | { kind: "fallback"; text: string; reason: string };
        const results: ProjectionResult[] = [];
        let responseBytes =
          searchTextEncoder.encode(JSON.stringify({ version: 1, results: [] })).length;
        const appendResult = (result: ProjectionResult): boolean => {
          const itemBytes = searchTextEncoder.encode(JSON.stringify(result)).length;
          const nextBytes = responseBytes + itemBytes + (results.length > 0 ? 1 : 0);
          if (nextBytes > MaximumSearchTextResponseBytes) return false;
          results.push(result);
          responseBytes = nextBytes;
          return true;
        };
        for (const source of sources as string[]) {
          let result: ProjectionResult;
          if (source.length > MaximumSourceCharacters) {
            result = { kind: "fallback", text: source, reason: "source_too_large" };
          } else {
            try {
              const text = await renderer.projectSearchText(source, request.signal);
              result =
                searchTextEncoder.encode(JSON.stringify({ kind: "projected", text })).length >
                    MaximumSearchTextItemBytes
                  ? { kind: "fallback", text: source, reason: "output_too_large" }
                  : { kind: "projected", text };
            } catch (error) {
              request.signal.throwIfAborted();
              result = {
                kind: "fallback",
                text: source,
                reason: projectionFallbackReason(error),
              };
            }
          }
          if (!appendResult(result)) {
            return Response.json({ code: "projection_too_large" }, { status: 413 });
          }
        }
        return Response.json({ version: 1, results });
      }
      if (
        body.version !== 1 || typeof body.documentId !== "string" || typeof body.source !== "string"
      ) {
        return Response.json({ code: "invalid_request" }, { status: 400 });
      }
      if (
        (body.progressive !== undefined && typeof body.progressive !== "boolean") ||
        (body.compileOnly !== undefined && typeof body.compileOnly !== "boolean") ||
        ((body.progressive || body.compileOnly) && path !== "/v1/assistant") ||
        (body.compileOnly && !body.progressive)
      ) return Response.json({ code: "invalid_request" }, { status: 400 });
      const replyId = body.replyId;
      const replyOnce = body.replyOnce;
      const replyPath = path === "/v1/assistant" ||
        (path === "/v1/vue" && body.actorPluginId !== undefined);
      if (
        replyId !== undefined &&
        (!replyPath || typeof replyId !== "string" ||
          !/^[A-Za-z0-9][A-Za-z0-9_-]{0,63}$/.test(replyId))
      ) return Response.json({ code: "invalid_request" }, { status: 400 });
      if (
        replyOnce !== undefined &&
        (!replyPath || replyId === undefined || !Array.isArray(replyOnce) ||
          replyOnce.length > 512 ||
          replyOnce.some((key) =>
            typeof key !== "string" || !/^[A-Za-z0-9][A-Za-z0-9._:-]{0,63}$/.test(key)
          ) || new Set(replyOnce).size !== replyOnce.length)
      ) return Response.json({ code: "invalid_request" }, { status: 400 });
      const vue = body.vue as { version?: number; format?: string } | undefined;
      if (
        path === "/v1/vue" &&
        (typeof vue !== "object" || vue === null || vue.version !== 1 ||
          !["markdown", "sfc"].includes(vue.format ?? ""))
      ) return Response.json({ code: "invalid_request" }, { status: 400 });
      const actorPluginId = body.actorPluginId;
      const actorGrant = body.actorGrant;
      const actorRenderId = body.actorRenderId;
      const actorWorkspaceRoot = body.actorWorkspaceRoot;
      if (
        actorPluginId !== undefined &&
        (path !== "/v1/vue" || typeof actorPluginId !== "string" ||
          !/^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$/.test(actorPluginId))
      ) return Response.json({ code: "invalid_request" }, { status: 400 });
      if (
        actorGrant !== undefined &&
        (typeof actorGrant !== "string" || !/^[A-Za-z0-9_-]{1,256}$/.test(actorGrant))
      ) return Response.json({ code: "invalid_request" }, { status: 400 });
      if (
        actorRenderId !== undefined &&
        (typeof actorRenderId !== "string" || !/^[A-Za-z0-9_-]{1,128}$/.test(actorRenderId))
      ) return Response.json({ code: "invalid_request" }, { status: 400 });
      if (
        actorWorkspaceRoot !== undefined &&
        (typeof actorWorkspaceRoot !== "string" || actorWorkspaceRoot.length === 0 ||
          actorWorkspaceRoot.length > 4096 || actorWorkspaceRoot.includes("\0") ||
          actorPluginId === undefined)
      ) return Response.json({ code: "invalid_request" }, { status: 400 });
      if ((actorPluginId === undefined) !== (actorGrant === undefined)) {
        return Response.json({ code: "invalid_request" }, { status: 400 });
      }
      if ((actorPluginId === undefined) !== (actorRenderId === undefined)) {
        return Response.json({ code: "invalid_request" }, { status: 400 });
      }
      if (actorPluginId !== undefined && hostAccess === undefined) {
        return Response.json({ code: "invalid_request" }, { status: 400 });
      }
      const actorAccess = actorPluginId === undefined ? undefined : createActorAccess(
        actorPluginId as string,
        hostAccess!.actorBaseUrl,
        hostAccess!.hostToken,
        actorGrant as string,
        actorRenderId as string,
        actorWorkspaceRoot as string | undefined,
        hostAccess!.fetch ?? globalThis.fetch,
        request.signal,
      );
      const replyContext = replyId === undefined
        ? undefined
        : { id: replyId as string, completed: (replyOnce ?? []) as string[] };
      let artifacts: { readonly key: string; readonly html: string }[] | undefined;
      if (body.artifacts !== undefined) {
        if (
          !Array.isArray(body.artifacts) || body.artifacts.length > 64 ||
          body.artifacts.some((item) =>
            typeof item !== "object" || item === null ||
            typeof (item as Record<string, unknown>).key !== "string" ||
            !/^[A-Za-z0-9_-]{1,64}$/.test((item as Record<string, unknown>).key as string) ||
            typeof (item as Record<string, unknown>).html !== "string" ||
            ((item as Record<string, unknown>).html as string).length > 262_144
          ) ||
          new Set(body.artifacts.map((item) => (item as { key: string }).key)).size !==
            body.artifacts.length
        ) return Response.json({ code: "invalid_request" }, { status: 400 });
        artifacts = body.artifacts as { readonly key: string; readonly html: string }[];
      }
      const output = path === "/v1/assistant"
        ? await renderer.renderAssistant(
          body.documentId,
          body.source,
          request.signal,
          body.progressive ? { compileOnly: body.compileOnly === true } : undefined,
          replyContext,
          artifacts,
        )
        : path === "/v1/vue"
        ? await renderer.renderVue(
          body.documentId,
          body.source,
          vue?.format as "markdown" | "sfc",
          request.signal,
          actorAccess,
          replyContext,
        )
        : path === "/v1/template"
        ? await renderer.renderTemplate(
          body.documentId,
          body.source,
          captureTemplate(body.template),
          request.signal,
        )
        : await renderer.render(body.documentId, body.source, request.signal, artifacts);
      return Response.json({
        version: 1,
        documentId: output.documentId,
        html: output.html,
        renderedSource: output.renderedSource,
        diagnostics: output.diagnostics,
        ...(output.replyOnceExecuted?.length ? { replyOnce: output.replyOnceExecuted } : {}),
        css: output.vue?.css,
        vue: output.vue
          ? {
            version: 1,
            code: output.vue.code,
            scopeId: output.vue.scopeId,
            setupKey: output.vue.setupKey,
            renderCode: output.vue.renderCode,
          }
          : undefined,
        expressions: output.expressions?.map(({ state, dependencies, code }) => ({
          state,
          dependencies,
          code,
        })),
      });
    } catch (error) {
      if (
        error instanceof SyntaxError ||
        error instanceof TemplateInputError
      ) {
        return Response.json({ code: "invalid_request" }, { status: 400 });
      }
      if (error instanceof VueComponentError) {
        return Response.json({
          code: error.code,
          diagnostics: error.diagnostics,
          ...(error.replyOnceExecuted?.length ? { replyOnce: error.replyOnceExecuted } : {}),
        }, {
          status: error.code.startsWith("component_") ? 503 : 400,
        });
      }
      if (error instanceof OutputRenderingError) {
        return Response.json({ code: error.code }, { status: 400 });
      }
      // The request and document text can contain secrets. Only a fixed code crosses this boundary.
      return Response.json({ code: "render_failed" }, { status: 503 });
    }
  };
}

function projectionFallbackReason(error: unknown): string {
  if (error instanceof OutputRenderingError) return error.code;
  if (error instanceof TemplateInputError) return "invalid_template";
  return "projection_failed";
}

function createActorAccess(
  pluginId: string,
  baseUrl: string,
  hostToken: string,
  grantToken: string,
  renderId: string,
  workspaceRoot: string | undefined,
  fetchImpl: typeof globalThis.fetch,
  signal: AbortSignal,
): SsrActorAccess {
  const url = new URL(
    `/v1/plugins/${encodeURIComponent(pluginId)}/actor-calls`,
    baseUrl,
  );
  if (workspaceRoot !== undefined) url.searchParams.set("workspaceRoot", workspaceRoot);
  return {
    async call(request, requestSignal) {
      const body = encodeActorWireFrame({
        version: ACTOR_WIRE_VERSION,
        type: ACTOR_CALL_WIRE_TYPE,
        specifier: request.specifier,
        actor: request.actor,
        method: request.method,
        argumentCount: request.argumentCount,
      }, request.argumentsGraph);
      const callSignal = requestSignal === undefined
        ? signal
        : AbortSignal.any([signal, requestSignal]);
      const response = await fetchImpl(url, {
        method: "POST",
        headers: {
          authorization: `Bearer ${hostToken}`,
          "x-maieutics-actor-grant": grantToken,
          "x-maieutics-actor-render": renderId,
          "content-type": ACTOR_CALL_CONTENT_TYPE,
          accept: ACTOR_RESULT_CONTENT_TYPE,
        },
        body,
        signal: callSignal,
      });
      if (!response.ok) {
        let failure: unknown;
        try {
          failure = await response.json();
        } catch {
          // Keep the fixed failure text when the host did not return JSON.
        }
        throw actorErrorFromPayload(failure);
      }
      let frame;
      try {
        frame = decodeActorWireFrame(new Uint8Array(await response.arrayBuffer()));
      } catch {
        throw new ActorResultDecodingError("The Actor result frame could not be decoded.");
      }
      if (
        frame.header.version !== ACTOR_WIRE_VERSION ||
        frame.header.type !== ACTOR_RESULT_WIRE_TYPE
      ) {
        throw new ActorResultDecodingError("The Actor result frame has an invalid header.");
      }
      if (frame.header.kind === "void") {
        if (frame.payload.length !== 0) {
          throw new ActorResultDecodingError("A void Actor result cannot carry a value.");
        }
        return { kind: "void" };
      }
      if (frame.header.kind === "value") {
        if (frame.payload.length === 0) {
          throw new ActorResultDecodingError("A value Actor result must carry a value.");
        }
        return { kind: "value", valueGraph: frame.payload } satisfies ActorResultGraph;
      }
      throw new ActorResultDecodingError("The Actor result frame has an invalid kind.");
    },
  };
}

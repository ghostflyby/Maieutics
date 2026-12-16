/**
 * Maieutics plugin SDK.
 *
 * A plugin is a standard Deno package (deno.json with `name`, `version`,
 * `exports`, and the standard `permissions` field). The kernel discovers a
 * plugin by the presence of a `maieutics` marker field in its deno.json and
 * creates one worker per non-`.` exports entry. Each worker imports its export
 * module and scans the top-level exports for actor surfaces and extension
 * points.
 *
 * Actor surfaces (cross-plugin interop) are declared with `defineActor`; their
 * compile-time type is worker-actor's `Remote<T>` projection, and their runtime
 * calls cross to the owning plugin through worker-actor's reference-acquire
 * machinery (`actor_ref.ts`), never through Maieutics-authored RPC frames.
 *
 * Extension points are identified by versioned global symbols
 * (`Symbol.for("maieutics/extensionPoint/v1/...")`). The host and every worker
 * isolate resolve the same symbol through the global registry, so identity
 * does not depend on module singletons. An export value belongs to an
 * extension point when it carries the marker symbol; the value is either an
 * object with a `handler` method or a callable function.
 */

import { finishCall, installCancelListener, startCall } from "./callCancellation.ts";
import {
  ACTOR_CODEC_TAG,
  actorRefCodec,
  clearActorExports,
  clearNamespaceSurface,
  decodeActorValue,
  encodeActorValue,
  flattenSurface,
  REF_PROXY_BRAND,
  registerActorExport,
  type RemoteActor,
  remoteActor,
  setNamespaceSurface,
  setSpecifierAcquire,
} from "./actor_ref.ts";
import {
  CODEC_PLACEHOLDER_KEY,
  connectChannel,
  type DecodeContext,
  getActiveRegistry,
  type PeerRpc,
  registerControlHandler,
} from "./actor-runtime/codec.ts";
import { attachLazyIterator, type LinkHandle, serveWorker } from "./actor-runtime/mod.ts";
import { collectionStreamCodec, markCollectionStream } from "./collection_stream.ts";
import { admissionMailboxFor, type AdmissionRequestFrame, answerAdmission } from "./admission.ts";
import { reactiveRefCodec } from "./reactive_ref.ts";
import { httpCodec } from "./http_codec.ts";
import {
  bindDefiningWorker,
  collection,
  type CollectionStream,
  type CollectionValue,
  createRemoteIdentity,
  CURRENT_MODULE,
  defineExtensionPoint as defineReactiveExtensionPoint,
  defineServiceExtensionPoint as defineServiceExtensionPointReactive,
  evaluateAdmissionHook,
  type ExtensionPointIdentity,
  isExtensionPoint,
  isLocalExtensionPoint,
  isRemoteExtensionPoint,
  provide,
  providerCount,
  type ProviderRegistration,
  type ReactiveValue,
  type Remote,
  setRemoteProvide,
  setRemoteUnprovide,
  setValueTransformer,
  setValueUntransformer,
  setWorkerSpecifier,
  shallowRef,
  snapshot,
  subscribe,
  unprovide,
  values,
} from "./reactive.ts";

const NAMESPACE = "maieutics/extensionPoint/v1";

/** Versioned extension point identity markers. */
export const ExtensionPoint: {
  readonly McpDiscover: symbol;
  readonly McpAdjust: symbol;
  readonly PluginEvent: symbol;
  /** Requires approval of AgentToolPreInvoke under inspections.agentHooks for this worker export. */
  readonly AgentToolPreInvoke: symbol;
  /** Requires separate approval of AgentToolPostInvoke for this worker export. */
  readonly AgentToolPostInvoke: symbol;
  readonly Command: symbol;
  readonly ContextProvider: symbol;
  readonly ResourceProvider: symbol;
  readonly SessionLifecycle: symbol;
  readonly ToolPreInvoke: symbol;
  readonly ToolPostInvoke: symbol;
  readonly Tool: symbol;
  readonly UiEvent: symbol;
  readonly Skills: symbol;
  readonly SystemPrompt: symbol;
  readonly CompactionPrompt: symbol;
  readonly SessionTitle: symbol;
  readonly ModelProviderAuth: symbol;
  readonly ChatProvider: symbol;
} = {
  McpDiscover: Symbol.for(`${NAMESPACE}/mcp.discover`),
  McpAdjust: Symbol.for(`${NAMESPACE}/mcp.adjust`),
  PluginEvent: Symbol.for(`${NAMESPACE}/plugin.event`),
  AgentToolPreInvoke: Symbol.for(`${NAMESPACE}/agent.tools.preInvoke`),
  AgentToolPostInvoke: Symbol.for(`${NAMESPACE}/agent.tools.postInvoke`),
  Command: Symbol.for(`${NAMESPACE}/composer.command`),
  ContextProvider: Symbol.for(`${NAMESPACE}/composer.context`),
  ResourceProvider: Symbol.for(`${NAMESPACE}/resource.provider`),
  SessionLifecycle: Symbol.for(`${NAMESPACE}/agent.session`),
  ToolPreInvoke: Symbol.for(`${NAMESPACE}/tools.preInvoke`),
  ToolPostInvoke: Symbol.for(`${NAMESPACE}/tools.postInvoke`),
  Tool: Symbol.for(`${NAMESPACE}/tool`),
  UiEvent: Symbol.for(`${NAMESPACE}/ui.event`),
  Skills: Symbol.for(`${NAMESPACE}/skills.generate`),
  SystemPrompt: Symbol.for(`${NAMESPACE}/system.prompt`),
  CompactionPrompt: Symbol.for(`${NAMESPACE}/compaction.prompt`),
  SessionTitle: Symbol.for(`${NAMESPACE}/session.title`),
  ModelProviderAuth: Symbol.for(`${NAMESPACE}/model.provider.auth`),
  ChatProvider: Symbol.for(`${NAMESPACE}/model.provider.chat`),
};

export type ExtensionPointName = keyof typeof ExtensionPoint;

/** Connection descriptor exported by `mcp.discover`; discovery only, never connection. */
export type McpDiscovery =
  | {
    module: string;
    transport: {
      type: "stdio";
      command: string;
      args?: readonly string[];
      env?: Readonly<Record<string, string>>;
    };
  }
  | {
    module: string;
    transport: {
      type: "http";
      url: string;
      headers?: Readonly<Record<string, string>>;
    };
  };

/** Why the host asked for a discovery pass. */
export interface DiscoverContext {
  readonly reason: "registry_update" | "startup" | "config-changed";
}

/**
 * `skills.generate` — compute the plugin's skill catalog contribution (ADR 0039
 * stage 2). The kernel invokes the export at load, reload, approval, and trigger
 * boundaries; the returned descriptors merge into the session skill catalog below
 * every filesystem source. The handler sees the live workspace root, never
 * arbitrary environment.
 */
export interface SkillsContext {
  readonly workspaceRoot: string | null;
}

/** Canonical prompt orchestration phases ordered from prefix-stable to per-run. */
export type PromptPhaseName =
  | "base"
  | "capabilities"
  | "catalog"
  | "workspace"
  | "memory"
  | "session"
  | "task";

/** Output consumer kind and supported media reported to `SystemPrompt` hooks. */
export interface SystemPromptOutputTarget {
  /** Output consumer kind for the active run. */
  readonly kind: "human" | "parentAgent" | "unattended";
  /** Media modalities the output target can render or inspect. */
  readonly media: {
    /** Whether the target accepts text output. */
    readonly text: boolean;
    /** Whether the target accepts structured output. */
    readonly structured: boolean;
    /** Whether the target accepts image artifacts. */
    readonly image: boolean;
    /** Whether the target accepts document artifacts. */
    readonly document: boolean;
  };
}

/** Declarative applicability predicates evaluated against a run's active surface. */
export interface SystemPromptApplicability {
  /** Exact admitted tool names; matches when at least one is present. */
  readonly tools?: readonly string[];
  /** Exact MCP server IDs backing admitted tools; matches when at least one is present. */
  readonly mcp?: readonly string[];
  /** Active extension-point catalog names; matches when at least one is active. */
  readonly extensions?: readonly string[];
  /** Run roles (`root`, `child`, `detached`) that admit this entry. */
  readonly runKinds?: readonly ("root" | "child" | "detached")[];
  /** Output target kinds that admit this entry. */
  readonly outputTargets?: readonly ("human" | "parentAgent" | "unattended")[];
  /** Model capability names that admit this entry. */
  readonly capabilities?: readonly string[];
}

/** Per-conversation-run instruction hook context; no base prompt, transcript or secrets are provided.
 * The approved manifest must select its export with `extensions.SystemPrompt: [{provider: "main"}]`.
 */
export interface SystemPromptContext {
  /** Active workspace root path, or `null` when no workspace is bound. */
  readonly workspaceRoot: string | null;
  /** Role of the active run in the conversation tree. */
  readonly runKind: "root" | "child" | "detached";
  /** Output consumer capabilities for this run, or `null` when unspecified. */
  readonly outputTarget: SystemPromptOutputTarget | null;
  /** Sorted names of tools admitted to this run. */
  readonly tools: readonly string[];
  /** Sorted IDs of MCP servers backing admitted tools. */
  readonly mcpServers: readonly string[];
  /** Sorted model capability names reported for this run. */
  readonly capabilities: readonly string[];
  /** Read-only per-contributor options from `Prompts.Contributors` configuration. */
  readonly options: Readonly<Record<string, unknown>>;
}

/** A system-level instruction, active only while the declaring plugin remains approved.
 * Names are unique ASCII letters/digits/`-_.` (1–64 characters); content is 1–16,384 characters.
 */
export interface SystemPromptEntry {
  /** Unique entry name within the contributing plugin. */
  readonly name: string;
  /** Literal system instruction text. */
  readonly content: string;
  /** Target orchestration phase (`base` is reserved for the host). */
  readonly phase?: Exclude<PromptPhaseName, "base">;
  /** Intra-phase ordering priority (`-1000`..`1000`, ascending). */
  readonly priority?: number;
  /** Additional applicability filter intersected with any manifest selector filter. */
  readonly appliesTo?: SystemPromptApplicability;
  /** Whether the producer already truncated the content to stay within its budget. */
  readonly truncated?: boolean;
}

export interface SystemPromptObjectInput {
  handler(context: SystemPromptContext): SystemPromptEntry[] | Promise<SystemPromptEntry[]>;
}

export interface SystemPromptObject extends SystemPromptObjectInput {
  readonly [ExtensionPoint.SystemPrompt]: true;
}

export type SystemPromptFunctionInput = (
  context: SystemPromptContext,
) => SystemPromptEntry[] | Promise<SystemPromptEntry[]>;

export type SystemPromptFunction = SystemPromptFunctionInput & {
  readonly [ExtensionPoint.SystemPrompt]: true;
};

export type SystemPromptInput = SystemPromptObjectInput | SystemPromptFunctionInput;
export type SystemPrompt = SystemPromptObject | SystemPromptFunction;

/** One compaction instruction contributed by a plugin. */
export interface CompactionPromptEntry {
  /** Unique entry name within the contributing plugin (1-64 ASCII letters/digits/`-_.`). */
  readonly name: string;
  /** Literal compaction guidance; at most 4,096 characters. */
  readonly content: string;
  /** Intra-source ordering priority (`-1000`..`1000`, ascending). */
  readonly priority?: number;
}

/** Context for one history-compaction instruction request. */
export interface CompactionPromptContext {
  /** Active workspace root, or `null` when no workspace is bound. */
  readonly workspaceRoot: string | null;
  /** Trigger: `"auto"` for automatic compaction, `"command"` for `/compact`, or a host-provided reason. */
  readonly trigger: string;
  /** Total committed turns before compaction. */
  readonly turnCount: number;
  /** Number of older turns replaced by the generated summary. */
  readonly cutoffTurns: number;
  /** Number of recent turns retained verbatim. */
  readonly retainedTurns: number;
  /** Maximum summary length the model may return. */
  readonly maxSummaryCharacters: number;
  /** Reserved; the kernel currently passes an empty object. */
  readonly options: Readonly<Record<string, unknown>>;
}

/** Collects bounded compaction guidance for one run. */
export interface CompactionPromptObjectInput {
  /** Returns the compaction directives contributed by this provider. */
  handler(
    context: CompactionPromptContext,
  ): CompactionPromptEntry[] | Promise<CompactionPromptEntry[]>;
}

/** Object-form `CompactionPrompt` extension point. */
export interface CompactionPromptObject extends CompactionPromptObjectInput {
  /** Marks this export as a `CompactionPrompt` provider. */
  readonly [ExtensionPoint.CompactionPrompt]: true;
}

/** Handler signature for a `CompactionPrompt` export. */
export type CompactionPromptFunctionInput = (
  context: CompactionPromptContext,
) => CompactionPromptEntry[] | Promise<CompactionPromptEntry[]>;

/** Callable-form `CompactionPrompt` export. */
export type CompactionPromptFunction = CompactionPromptFunctionInput & {
  readonly [ExtensionPoint.CompactionPrompt]: true;
};

/** Input accepted by `defineExtensionPoint("CompactionPrompt", ...)`. */
export type CompactionPromptInput = CompactionPromptObjectInput | CompactionPromptFunctionInput;

/** The marked `CompactionPrompt` extension-point export. */
export type CompactionPrompt = CompactionPromptObject | CompactionPromptFunction;

/** Context for one session-title request; excerpts are sanitized by the kernel. */
export interface SessionTitleContext {
  /** First user request text, bounded by the kernel. */
  readonly initialRequest: string;
  /** Latest assistant answer excerpt, or `null` when unavailable. */
  readonly latestAnswer: string | null;
  /** Current display title, when the session already has one. */
  readonly currentTitle: string | null;
  /** The session's resolved model profile id, when known. */
  readonly profile?: string | null;
  /** Reserved; the kernel currently passes an empty object. */
  readonly options: Readonly<Record<string, unknown>>;
}

/** Result of a `SessionTitle` attempt; a null title declines to name the session. */
export interface SessionTitleResult {
  /** The generated title, or `null` to keep the current title. */
  readonly title: string | null;
}

/** Object-form `SessionTitle` extension point. */
export interface SessionTitleObjectInput {
  /** Generates one session title candidate, or `null` to decline naming. */
  handler(context: SessionTitleContext): SessionTitleResult | Promise<SessionTitleResult>;
}

/** Object-form `SessionTitle` export. */
export interface SessionTitleObject extends SessionTitleObjectInput {
  /** Marks this export as a `SessionTitle` provider. */
  readonly [ExtensionPoint.SessionTitle]: true;
}

/** Handler signature for a `SessionTitle` export. */
export type SessionTitleFunctionInput = (
  context: SessionTitleContext,
) => SessionTitleResult | Promise<SessionTitleResult>;

/** Callable-form `SessionTitle` export. */
export type SessionTitleFunction = SessionTitleFunctionInput & {
  readonly [ExtensionPoint.SessionTitle]: true;
};

/** Input accepted by `defineExtensionPoint("SessionTitle", ...)`. */
export type SessionTitleInput = SessionTitleObjectInput | SessionTitleFunctionInput;

/** The marked `SessionTitle` extension-point export. */
export type SessionTitle = SessionTitleObject | SessionTitleFunction;

/** One generated skill: the catalog entry plus an inline bounded body. */
export interface SkillGeneration {
  readonly name: string;
  readonly description: string;
  readonly body?: string;
}

/**
 * `mcp.adjust` — adjust the MCP declaration surface of dependency plugins
 * (ADR 0034). The handler sees declarations only (server definitions and tool
 * listings); it is never on the tool-call path, and the kernel routes every
 * invocation to the owning server, so an adjuster structurally cannot observe
 * call-time input or output.
 */
export interface McpAdjustServer {
  /** Kernel server id: `plugin:<ownerPluginId>::<key>`. */
  readonly id: string;
  /** Drop the server from the composed view (composition reason only). */
  readonly drop?: boolean;
}

/** One exposed tool in an adjusted listing. Entries must map an input identity
 * (`aliasOf`); omission from the returned array removes the tool; a `name`
 * different from `aliasOf` renames it (the original name survives only if also
 * listed). `description`/`inputSchema` override the declaration. */
export interface McpAdjustedTool {
  readonly aliasOf: string;
  readonly name?: string;
  readonly description?: string;
  readonly inputSchema?: Record<string, unknown>;
}

/** `plugin.event` — a manifest-declared trigger fired on the host (ADR 0036).
 * The runtime holds the listener (watch/cron/interval); delivery wakes the worker
 * (ADR 0035) and dispatches here. Handlers run under the plugin's own grants and
 * should reconcile state on wake: delivery is at-least-once. */
export interface PluginEventContext {
  readonly trigger: string;
  readonly firedAt: string;
  readonly detail?: {
    readonly kind?: "watch" | "cron" | "interval";
    readonly paths?: readonly string[];
    readonly expression?: string;
    readonly seconds?: number;
  };
}

export interface McpAdjustContext {
  readonly reason: "composition" | "tools";
  /** Composition: the in-scope server definitions (owners of the declared
   * dependencies only). Return the servers to keep (drop flags applied). */
  readonly servers?: readonly McpAdjustServer[];
  /** Tools: the server whose listing was materialized. */
  readonly server?: string;
  /** Tools: the current tool listing (name/description/inputSchema). */
  readonly tools?: readonly {
    readonly name: string;
    readonly description?: string;
    readonly inputSchema?: Record<string, unknown>;
  }[];
}

/** Decision returned by a pre-invoke hook; hook chain semantics, not observation. */
export type ToolHookDecision =
  | { action: "continue" }
  | { action: "replace"; arguments?: Record<string, unknown> }
  | { action: "reject"; error: { code: string; message: string } };

/** Tool invocation as seen by a hook. */
export interface ToolInvokeContext {
  readonly tool: string;
  readonly arguments: Record<string, unknown>;
  readonly callId: string;
}

/** Tool invocation result as seen by a post hook; observation only. Content
 * observation (ADR 0032) requires the manifest `inspections.contentReadAll`
 * declaration — without it the hook fires without the result payload. */
export interface ToolPostInvokeContext extends ToolInvokeContext {
  readonly status: "ok" | "error" | "cancelled";
  readonly result: unknown;
  /** The content origin of the invocation (always "tool" for script tools). */
  readonly origin?: string;
  /** The presenting REPL session of the invocation. */
  readonly sessionId?: string;
}

export interface McpDiscoverObjectInput {
  handler(context: DiscoverContext): McpDiscovery[] | Promise<McpDiscovery[]>;
}

export interface McpDiscoverObject extends McpDiscoverObjectInput {
  readonly [ExtensionPoint.McpDiscover]: true;
}

export type McpDiscoverFunctionInput = (
  context: DiscoverContext,
) => McpDiscovery[] | Promise<McpDiscovery[]>;

export type McpDiscoverFunction = McpDiscoverFunctionInput & {
  readonly [ExtensionPoint.McpDiscover]: true;
};

export interface SkillsObjectInput {
  handler(context: SkillsContext): SkillGeneration[] | Promise<SkillGeneration[]>;
}

export interface SkillsObject extends SkillsObjectInput {
  readonly [ExtensionPoint.Skills]: true;
}

export type SkillsFunctionInput = (
  context: SkillsContext,
) => SkillGeneration[] | Promise<SkillGeneration[]>;

export type SkillsFunction = SkillsFunctionInput & {
  readonly [ExtensionPoint.Skills]: true;
};

export type SkillsInput = SkillsObjectInput | SkillsFunctionInput;
export type Skills = SkillsObject | SkillsFunction;

export type McpDiscoverInput =
  | McpDiscoverObjectInput
  | McpDiscoverFunctionInput;
export type McpDiscover = McpDiscoverObject | McpDiscoverFunction;

/**
 * `ModelProviderAuth` — dynamic credential acquisition for a declarative model
 * provider. The kernel invokes the export when a request needs a token and the
 * provider declaration selected `resolve-auth`. The returned token is cached
 * until shortly before `expiresAt` (Unix seconds).
 */
export interface ModelProviderAuthContext {
  readonly providerId: string;
  readonly pluginId: string;
}

export interface ModelProviderAuthResult {
  readonly token: string;
  readonly header?: string;
  readonly scheme?: string;
  readonly expiresAt?: number;
}

export interface ModelProviderAuthObjectInput {
  handler(
    context: ModelProviderAuthContext,
  ): ModelProviderAuthResult | Promise<ModelProviderAuthResult>;
}

export interface ModelProviderAuthObject extends ModelProviderAuthObjectInput {
  readonly [ExtensionPoint.ModelProviderAuth]: true;
}

export type ModelProviderAuthFunctionInput = (
  context: ModelProviderAuthContext,
) => ModelProviderAuthResult | Promise<ModelProviderAuthResult>;

export type ModelProviderAuthFunction = ModelProviderAuthFunctionInput & {
  readonly [ExtensionPoint.ModelProviderAuth]: true;
};

export type ModelProviderAuthInput =
  | ModelProviderAuthObjectInput
  | ModelProviderAuthFunctionInput;
export type ModelProviderAuth = ModelProviderAuthObject | ModelProviderAuthFunction;

/** One content item in the canonical request the kernel sends a ChatProvider. */
export interface ChatProviderContent {
  readonly type:
    | "text"
    | "reasoning"
    | "image"
    | "document"
    | "function_call"
    | "function_result";
  readonly text?: string;
  readonly mediaType?: string;
  readonly data?: string;
  readonly protectedData?: string;
  readonly callId?: string;
  readonly name?: string;
  readonly arguments?: Record<string, unknown>;
  readonly result?: unknown;
}

export interface ChatProviderMessage {
  readonly role: "system" | "user" | "assistant" | "tool";
  readonly contents: readonly ChatProviderContent[];
}

export interface ChatProviderTool {
  readonly name: string;
  readonly description?: string;
  readonly parameters: Record<string, unknown>;
}

export interface ChatProviderRequest {
  readonly model: string;
  readonly messages: readonly ChatProviderMessage[];
  readonly tools?: readonly ChatProviderTool[];
  readonly options?: {
    readonly maxOutputTokens?: number;
    readonly temperature?: number;
    readonly instructions?: string;
  };
}

/** One canonical streamed chunk. `finish` ends the provider's stream. */
export type ChatProviderChunk =
  | { readonly type: "text"; readonly text: string }
  | {
    readonly type: "reasoning";
    readonly text?: string;
    readonly signature?: string;
  }
  | {
    readonly type: "tool_call";
    readonly callId?: string;
    readonly name: string;
    readonly arguments?: Record<string, unknown>;
  }
  | {
    readonly type: "usage";
    readonly usage: {
      readonly inputTokens?: number;
      readonly outputTokens?: number;
      readonly totalTokens?: number;
      readonly cachedInputTokens?: number;
      readonly reasoningTokens?: number;
    };
  }
  | {
    readonly type: "finish";
    readonly finishReason?: "stop" | "tool_calls" | "length" | "content_filter";
  };

export interface ChatProviderContext {
  readonly signal: AbortSignal;
}

export type ChatProviderHandler = (
  request: ChatProviderRequest,
  context: ChatProviderContext,
) => AsyncIterable<ChatProviderChunk> | Promise<AsyncIterable<ChatProviderChunk>>;

interface PluginChatStreamRequest {
  readonly phase: "open" | "next" | "close";
  readonly streamId?: string;
  readonly request?: ChatProviderRequest;
}

interface PluginChatStreamResponse {
  readonly streamId?: string;
  readonly chunk?: ChatProviderChunk;
  readonly done?: boolean;
  readonly error?: string;
}

/**
 * Declares a Tier 2 scriptable streaming provider. The export owns the HTTP
 * protocol and therefore requires an approved `net` grant; the kernel pulls
 * canonical chunks and records them in the normal transcript. The returned
 * surface implements the kernel's pull protocol (open/next/close) so streaming
 * stays incremental without a second transport.
 */
export function defineChatProvider(handler: ChatProviderHandler): ChatProvider {
  const streams = new Map<
    string,
    { iterator: AsyncIterator<ChatProviderChunk>; controller: AbortController }
  >();
  let sequence = 0;
  const dispatch = async (
    request: PluginChatStreamRequest,
  ): Promise<PluginChatStreamResponse> => {
    switch (request.phase) {
      case "open": {
        const id = `chat-${++sequence}-${Date.now().toString(36)}`;
        const controller = new AbortController();
        const iterable = await handler(request.request as ChatProviderRequest, {
          signal: controller.signal,
        });
        streams.set(id, { iterator: iterable[Symbol.asyncIterator](), controller });
        return { streamId: id };
      }
      case "next": {
        const id = request.streamId ?? "";
        const stream = streams.get(id);
        if (stream === undefined) return { streamId: id, done: true };
        const next = await stream.iterator.next();
        if (next.done === true) {
          streams.delete(id);
          return { streamId: id, done: true };
        }
        return { streamId: id, chunk: next.value, done: false };
      }
      case "close": {
        const id = request.streamId ?? "";
        const stream = streams.get(id);
        if (stream !== undefined) {
          streams.delete(id);
          stream.controller.abort();
          await stream.iterator.return?.();
        }
        return { streamId: id, done: true };
      }
      default:
        throw new Error(`Unknown ChatProvider phase '${request.phase}'.`);
    }
  };
  return defineExtensionPoint("ChatProvider", dispatch) as unknown as ChatProvider;
}

export type ChatProviderDispatch = (
  request: PluginChatStreamRequest,
) => Promise<PluginChatStreamResponse>;

export interface ChatProviderObjectInput {
  handler: ChatProviderDispatch;
}

export type ChatProviderFunctionInput = ChatProviderDispatch;

export type ChatProviderInput = ChatProviderObjectInput | ChatProviderFunctionInput;

export interface ChatProviderObject extends ChatProviderObjectInput {
  readonly [ExtensionPoint.ChatProvider]: true;
}

export type ChatProviderFunction = ChatProviderDispatch & {
  readonly [ExtensionPoint.ChatProvider]: true;
};

export type ChatProvider = ChatProviderObject | ChatProviderFunction;

export interface ToolPreInvokeObjectInput {
  handler(
    context: ToolInvokeContext,
  ): ToolHookDecision | Promise<ToolHookDecision>;
}

export interface ToolPreInvokeObject extends ToolPreInvokeObjectInput {
  readonly [ExtensionPoint.ToolPreInvoke]: true;
}

export type ToolPreInvokeFunctionInput = (
  context: ToolInvokeContext,
) => ToolHookDecision | Promise<ToolHookDecision>;

export type ToolPreInvokeFunction = ToolPreInvokeFunctionInput & {
  readonly [ExtensionPoint.ToolPreInvoke]: true;
};

export type ToolPreInvokeInput =
  | ToolPreInvokeObjectInput
  | ToolPreInvokeFunctionInput;
export type ToolPreInvoke = ToolPreInvokeObject | ToolPreInvokeFunction;

export interface ToolPostInvokeObjectInput {
  handler(context: ToolPostInvokeContext): void | Promise<void>;
}

export interface ToolPostInvokeObject extends ToolPostInvokeObjectInput {
  readonly [ExtensionPoint.ToolPostInvoke]: true;
}

export type ToolPostInvokeFunctionInput = (
  context: ToolPostInvokeContext,
) => void | Promise<void>;

export type ToolPostInvokeFunction = ToolPostInvokeFunctionInput & {
  readonly [ExtensionPoint.ToolPostInvoke]: true;
};

export type ToolPostInvokeInput =
  | ToolPostInvokeObjectInput
  | ToolPostInvokeFunctionInput;
export type ToolPostInvoke = ToolPostInvokeObject | ToolPostInvokeFunction;

export interface McpAdjustObjectInput {
  handler(context: McpAdjustContext):
    | readonly McpAdjustedTool[]
    | Promise<readonly McpAdjustedTool[]>;
}

export interface McpAdjustObject extends McpAdjustObjectInput {
  readonly [ExtensionPoint.McpAdjust]: true;
}

export type McpAdjustFunctionInput = (
  context: McpAdjustContext,
) => readonly McpAdjustedTool[] | Promise<readonly McpAdjustedTool[]>;

export type McpAdjustFunction = McpAdjustFunctionInput & {
  readonly [ExtensionPoint.McpAdjust]: true;
};

export type McpAdjustInput = McpAdjustObjectInput | McpAdjustFunctionInput;
export type McpAdjust = McpAdjustObject | McpAdjustFunction;

export interface PluginEventObjectInput {
  handler(context: PluginEventContext): void | Promise<void>;
}

export interface PluginEventObject extends PluginEventObjectInput {
  readonly [ExtensionPoint.PluginEvent]: true;
}

export type PluginEventFunctionInput = (
  context: PluginEventContext,
) => void | Promise<void>;

export type PluginEventFunction = PluginEventFunctionInput & {
  readonly [ExtensionPoint.PluginEvent]: true;
};

export type PluginEventInput = PluginEventObjectInput | PluginEventFunctionInput;
export type PluginEvent = PluginEventObject | PluginEventFunction;

// —— Model-callable tools (the Tool extension point) ——

/** What the kernel sends to describe one tool export. */
export interface ToolDescribeRequest {
  readonly phase: "describe";
}

/** What the kernel sends to invoke one tool export. */
export interface ToolCallRequest {
  readonly phase: "call";
  readonly callId: string;
  readonly sessionId: string;
  readonly arguments: Record<string, unknown>;
}

/** What the kernel sends when it describes or calls one tool export. */
export type ToolRequest = ToolDescribeRequest | ToolCallRequest;

/** The describe response: exactly the fields the kernel persists as the tool definition. */
export interface ToolDefinitionPayload {
  readonly name: string;
  readonly description: string;
  readonly inputSchema: Record<string, unknown>;
  readonly timeoutMs?: number;
  /** Classification hints; the kernel applies MCP's defaults for absent members. */
  readonly annotations?: {
    readonly title?: string;
    readonly readOnly?: boolean;
    readonly destructive?: boolean;
    readonly idempotent?: boolean;
    readonly openWorld?: boolean;
  };
  /** Declarative top-level argument subset that identifies one scoped approval. */
  readonly approvalScope?: PluginToolApprovalScope;
}

/** Declares which top-level argument properties identify one scoped approval. */
export interface PluginToolApprovalScope {
  /** Unique ASCII property names (1-64 characters each) hashed by the kernel. */
  readonly keys: readonly string[];
}

/** The call response. `ok` values are rendered as the tool result's `value`. */
export type ToolResponse =
  | { readonly outcome: "ok"; readonly value: unknown }
  | { readonly outcome: "error"; readonly code: string; readonly message: string };

/**
 * The dispatch surface a tool export exposes. The overloads let a caller that knows
 * the phase receive the matching response type; the union form is what the host's
 * generic extension-point invocation uses.
 */
export interface ToolDispatch {
  (request: ToolDescribeRequest): Promise<ToolDefinitionPayload>;
  (request: ToolCallRequest): Promise<ToolResponse>;
  (request: ToolRequest): Promise<ToolDefinitionPayload | ToolResponse>;
}

/** The unmarked dispatch an extension-point host invokes for one tool export. */
export type ToolImplementationInput = ToolDispatch;

/** The marked extension-point export returned by `defineTool`. */
export type ToolImplementation = ToolDispatch & {
  readonly [ExtensionPoint.Tool]: true;
};

type LifecycleHandler<T, R> = ((context: T) => R | Promise<R>) | {
  handler(context: T): R | Promise<R>;
};

/** Shared session and run correlation fields on Agent lifecycle events. */
export interface AgentEventIdentity {
  /** Owning Agent session identifier. */
  readonly sessionId: string;
  /** Owning Agent run identifier. */
  readonly runId: string;
}

/** Agent tool metadata before approval. Arguments require inspections.contentReadAll. */
export interface AgentToolContext extends AgentEventIdentity {
  /** Lifecycle event discriminator. */
  readonly event: "tool.before";
  /** Tool call identifier. */
  readonly callId: string;
  /** Provider-visible tool name. */
  readonly tool: string;
  /** Tool arguments, present only when `inspections.contentReadAll` is approved. */
  readonly arguments?: unknown;
}

/** The monotonic tool-policy decision returned by an `AgentToolPreInvoke` hook. */
export type AgentToolPreInvokeDecision =
  | { readonly allow: boolean; readonly reason?: string }
  | {
    readonly decision: "allow" | "deny" | "requireApproval";
    readonly reason?: string;
  };

/** Only content observers receive the tool result envelope. */
export interface AgentToolResultContext extends Omit<AgentToolContext, "event"> {
  /** Lifecycle event discriminator. */
  readonly event: "tool.after";
  /** Terminal outcome of the tool invocation. */
  readonly status: "succeeded" | "failed" | "cancelled";
  /** Tool result envelope, present only when `inspections.contentReadAll` is approved. */
  readonly result?: unknown;
}

/** Session opening is delivered once, at the first admitted turn. */
export type SessionLifecycleContext =
  & AgentEventIdentity
  & (
    | { readonly event: "created" | "resumed" | "forked" | "turn.beforeSubmit" }
    | { readonly event: "turn.completed"; readonly status: "succeeded" | "failed" | "cancelled" }
  );

/** Request sent to a plugin slash-command provider. */
export type CommandRequest = {
  readonly signal: AbortSignal;
  operation: "complete" | "execute";
  name: string;
  input: string;
  sessionId?: string;
};
/** Response returned by a plugin slash-command provider. */
export type CommandResult = { matches: string[] } | { markdown: string };
/** Request sent to a plugin `@` context provider. */
export type ContextProviderRequest = {
  readonly signal: AbortSignal;
  operation: "suggest" | "resolve";
  name: string;
  input: string;
  sessionId: string;
};
/** Response returned by a plugin `@` context provider. */
export type ContextProviderResult = { matches: string[] } | { text: string };
/** Request sent to a plugin virtual resource provider. */
export type ResourceProviderRequest =
  | { operation: "list"; name: string; readonly signal: AbortSignal }
  | {
    operation: "read";
    name: string;
    input: string;
    maxBytes: number;
    readonly signal: AbortSignal;
  };
/** Response returned by a plugin virtual resource provider. */
export type ResourceProviderResult =
  | { resources: { uri: string; name?: string; mimeType?: string }[] }
  | { text: string; mimeType?: string }
  | { base64: string; mimeType: string };

interface ExtensionPointShape<K extends ExtensionPointName> {
  context: K extends "McpDiscover" ? DiscoverContext
    : K extends "McpAdjust" ? McpAdjustContext
    : K extends "PluginEvent" ? PluginEventContext
    : K extends "AgentToolPreInvoke" ? AgentToolContext
    : K extends "AgentToolPostInvoke" ? AgentToolResultContext
    : K extends "Command" ? CommandRequest
    : K extends "ContextProvider" ? ContextProviderRequest
    : K extends "ResourceProvider" ? ResourceProviderRequest
    : K extends "SessionLifecycle" ? SessionLifecycleContext
    : K extends "ToolPreInvoke" ? ToolInvokeContext
    : K extends "Tool" ? ToolRequest
    : K extends "Skills" ? SkillsContext
    : K extends "SystemPrompt" ? SystemPromptContext
    : K extends "CompactionPrompt" ? CompactionPromptContext
    : K extends "SessionTitle" ? SessionTitleContext
    : K extends "ModelProviderAuth" ? ModelProviderAuthContext
    : K extends "ChatProvider" ? PluginChatStreamRequest
    : ToolPostInvokeContext;
  input: K extends "McpDiscover" ? McpDiscoverInput
    : K extends "McpAdjust" ? McpAdjustInput
    : K extends "PluginEvent" ? PluginEventInput
    : K extends "AgentToolPreInvoke"
      ? LifecycleHandler<AgentToolContext, AgentToolPreInvokeDecision>
    : K extends "AgentToolPostInvoke" ? LifecycleHandler<AgentToolResultContext, void>
    : K extends "Command" ? LifecycleHandler<CommandRequest, CommandResult>
    : K extends "ContextProvider" ? LifecycleHandler<ContextProviderRequest, ContextProviderResult>
    : K extends "ResourceProvider"
      ? LifecycleHandler<ResourceProviderRequest, ResourceProviderResult>
    : K extends "SessionLifecycle" ? LifecycleHandler<SessionLifecycleContext, void>
    : K extends "ToolPreInvoke" ? ToolPreInvokeInput
    : K extends "Tool" ? ToolImplementationInput
    : K extends "Skills" ? SkillsInput
    : K extends "SystemPrompt" ? SystemPromptInput
    : K extends "CompactionPrompt" ? CompactionPromptInput
    : K extends "SessionTitle" ? SessionTitleInput
    : K extends "ModelProviderAuth" ? ModelProviderAuthInput
    : K extends "ChatProvider" ? ChatProviderInput
    : ToolPostInvokeInput;
  impl: K extends "McpDiscover" ? McpDiscover
    : K extends "McpAdjust" ? McpAdjust
    : K extends "PluginEvent" ? PluginEvent
    : K extends "AgentToolPreInvoke"
      ? LifecycleHandler<AgentToolContext, AgentToolPreInvokeDecision> & {
        readonly [ExtensionPoint.AgentToolPreInvoke]: true;
      }
    : K extends "AgentToolPostInvoke" ? LifecycleHandler<AgentToolResultContext, void> & {
        readonly [ExtensionPoint.AgentToolPostInvoke]: true;
      }
    : K extends "Command" ? LifecycleHandler<CommandRequest, CommandResult> & {
        readonly [ExtensionPoint.Command]: true;
      }
    : K extends "ContextProvider"
      ? LifecycleHandler<ContextProviderRequest, ContextProviderResult> & {
        readonly [ExtensionPoint.ContextProvider]: true;
      }
    : K extends "ResourceProvider"
      ? LifecycleHandler<ResourceProviderRequest, ResourceProviderResult> & {
        readonly [ExtensionPoint.ResourceProvider]: true;
      }
    : K extends "SessionLifecycle" ? LifecycleHandler<SessionLifecycleContext, void> & {
        readonly [ExtensionPoint.SessionLifecycle]: true;
      }
    : K extends "ToolPreInvoke" ? ToolPreInvoke
    : K extends "Tool" ? ToolImplementation
    : K extends "Skills" ? Skills
    : K extends "SystemPrompt" ? SystemPrompt
    : K extends "CompactionPrompt" ? CompactionPrompt
    : K extends "SessionTitle" ? SessionTitle
    : K extends "ModelProviderAuth" ? ModelProviderAuth
    : K extends "ChatProvider" ? ChatProvider
    : ToolPostInvoke;
}

export type ExtensionPointInput<K extends ExtensionPointName> = ExtensionPointShape<K>["input"];

export type ExtensionPointImpl<K extends ExtensionPointName> = ExtensionPointShape<K>["impl"];

/**
 * Declares an extension point implementation by attaching the versioned marker
 * symbol and validating the invocation shape. The returned value keeps the
 * original runtime identity. This is the host-extension-point form; the
 * reactive contract-identity form (single-argument) lives on the `./reactive`
 * SDK path.
 */
interface CapabilityPending {
  resolve: (value: unknown) => void;
  reject: (error: Error) => void;
}

const capabilityPending = new Map<string, CapabilityPending>();
let capabilitySequence = 0;
const MODEL_COMPLETE_CAPABILITY_TIMEOUT_MS = 35_000;

/**
 * Requests one kernel capability on behalf of this plugin worker. The call is
 * relayed by the plugin host over the authenticated control bus and gated by
 * the kernel twice: the capability must be in the core catalog, and the
 * plugin's manifest (`maieutics.json` `capabilities`) must declare it.
 * Deny-by-default; unknown and undeclared capabilities reject with typed
 * messages. Workers only — outside a plugin worker realm there is no relay.
 */
export function callCapability<T = unknown>(
  capability: string,
  payload?: unknown,
  options?: { timeoutMs?: number },
): Promise<T> {
  const id = `capability-${++capabilitySequence}-${Date.now().toString(36)}`;
  return new Promise<T>((resolve, reject) => {
    const timer = setTimeout(() => {
      if (capabilityPending.delete(id)) {
        const error = new Error(
          `The capability call '${capability}' did not settle within its budget.`,
        ) as Error & { code?: string };
        error.code = "capability_timeout";
        reject(error);
      }
    }, options?.timeoutMs ?? 30_000);
    capabilityPending.set(id, {
      resolve: (value: unknown): void => {
        clearTimeout(timer);
        resolve(value as T);
      },
      reject: (error: Error): void => {
        clearTimeout(timer);
        reject(error);
      },
    });
    scopePostMessage({ type: "capability.request", id, capability, payload });
  });
}

/** The read-only IDE tools addressable through the kernel's `ide.query` capability. */
export type IdeQueryToolName =
  | "ide_diagnostics"
  | "ide_hover"
  | "ide_navigate"
  | "ide_document_symbols"
  | "ide_workspace_symbols"
  | "ide_request";

/** One workspace root exposed to a plugin through `workspace.read`. */
export interface WorkspaceRoot {
  /** Workspace URI of the root (`workspace://local` or `workspace://local/projects/<name>`). */
  readonly uri: string;
  /** Whether this root is the primary workspace or a healthy mounted project. */
  readonly kind: "workspace" | "project";
  /** Display name of the workspace or mounted project. */
  readonly name: string;
}

/** Result of `capabilities.workspace.getRoots()`. */
export interface WorkspaceRoots {
  /** Workspace root followed by every healthy mounted project root. */
  readonly roots: readonly WorkspaceRoot[];
}

/** The bounded result of `stat`. */
export interface WorkspaceStat {
  /** Whether the resolved workspace URI currently exists. */
  readonly exists: boolean;
  /** Canonical workspace URI when the target exists. */
  readonly uri?: string;
  /** Entry kind when the target exists. */
  readonly kind?: "file" | "directory" | "other";
  /** File length in bytes when `kind` is `"file"`. */
  readonly bytes?: number;
}

/** One entry returned by `capabilities.workspace.listEntries()`. */
export interface WorkspaceListEntry {
  /** Canonical workspace URI of the entry. */
  readonly uri: string;
  /** Basename of the entry. */
  readonly name: string;
  /** Whether the entry is a regular file or directory. */
  readonly kind: "file" | "directory";
}

/** Bounded directory listing returned by `capabilities.workspace.listEntries()`. */
export interface WorkspaceListing {
  /** Canonical workspace URI of the listed directory. */
  readonly uri: string;
  /** Discovered entries in breadth-first ordinal order. */
  readonly entries: readonly WorkspaceListEntry[];
  /** Whether traversal stopped early because `maxEntries` was reached. */
  readonly truncated: boolean;
}

/** Bounded UTF-8 text result returned by `capabilities.workspace.readText()`. */
export interface WorkspaceText {
  /** Canonical workspace URI of the file read. */
  readonly uri: string;
  /** Decoded UTF-8 text content. */
  readonly text: string;
  /** UTF-8 byte length of the file read. */
  readonly bytes: number;
}

/** Per-call options for workspace discovery. Reads are bounded by the kernel's global
 * workspace policy (containment, mounted-link health, and app/workspace permission
 * layers); session-scoped overrides are not consulted because capability calls carry
 * no authoritative invocation identity. */
export interface WorkspaceCallOptions {
  /** Optional per-call timeout budget in milliseconds. */
  readonly timeoutMs?: number;
}

/** Request for one bounded, tool-free auxiliary model completion. */
export interface ModelCompleteRequest {
  /** Configured model profile id, or omitted for the active default profile. */
  readonly profile?: string;
  /** Optional system instructions, at most 8,192 characters. */
  readonly systemPrompt?: string;
  /** User input text, at most 32,768 characters. */
  readonly input: string;
  /** Requested output token ceiling (default 256, clamped by the kernel to 1-2048). */
  readonly maxOutputTokens?: number;
}

/** Result of one auxiliary model completion. */
export interface ModelCompleteResult {
  /** Generated text, at most 32,768 characters. */
  readonly text: string;
  /** Model identifier that produced the text. */
  readonly modelId: string;
  /** Whether the kernel truncated text at the response ceiling. */
  readonly truncated: boolean;
}

/** One persisted memory note returned by `memory.read` or `memory.write`. */
export interface MemoryNote {
  /** Stable note identifier. */
  readonly id: string;
  /** Note scope: user-wide or workspace-project. */
  readonly scope: "user" | "project";
  /** Stored note text, bounded by the memory store. */
  readonly text: string;
  /** Creation timestamp. */
  readonly createdAt: string;
  /** Last mutation timestamp. */
  readonly updatedAt: string;
}

/** Result of listing one memory scope. */
export interface MemoryList {
  /** Notes in the requested scope, oldest first. */
  readonly notes: readonly MemoryNote[];
  /** Whether the kernel truncated the listing. */
  readonly truncated: boolean;
}

/** Input for creating or replacing one memory note. */
export interface MemoryWriteInput {
  /** Existing note id to replace; omit to create a new note. */
  readonly id?: string;
  /** Note text; the store preserves its existing size bounds. */
  readonly text: string;
}

/** Result of deleting one memory note. */
export interface MemoryDeleteResult {
  /** Whether the note existed and was deleted. */
  readonly deleted: boolean;
  /** Identifier of the deleted note. */
  readonly id: string;
}

/** Read-only session metadata exposed by `session.read`. */
export interface SessionMetadata {
  /** Canonical session identifier. */
  readonly sessionId: string;
  /** Display title, or `null` before a title exists. */
  readonly title: string | null;
  /** Effective title mode (`auto`, `initial`, or `manual`). */
  readonly titleMode: string;
  /** Whether the title was manually authored. */
  readonly manualTitle: boolean;
  /** Number of committed turns. */
  readonly turnCount: number;
  /** Model profile associated with the session, when known. */
  readonly modelProfile: string | null;
  /** Session creation time in ISO-8601 form, when stored. */
  readonly createdAt: string | null;
  /** Last activity time in ISO-8601 form, when stored. */
  readonly updatedAt: string | null;
}

/** One sanitized committed-turn excerpt. */
export interface SessionTurn {
  /** Run that produced the turn. */
  readonly runId: string;
  /** First user text of the turn. */
  readonly userText: string;
  /** Last assistant text of the turn. */
  readonly assistantText: string;
  /** Turn timestamp in ISO-8601 form, when known. */
  readonly createdAt: string | null;
}

/** Ordered committed-turn excerpts returned by `session.read`. */
export interface SessionTurns {
  /** Canonical session identifier. */
  readonly sessionId: string;
  /** Excerpts in chronological order. */
  readonly turns: readonly SessionTurn[];
  /** Whether the kernel truncated or omitted turns to satisfy bounds. */
  readonly truncated: boolean;
}

/** Per-call options for bounded session metadata reads. */
export interface SessionReadOptions {
  /** Optional per-call timeout budget in milliseconds. */
  readonly timeoutMs?: number;
  /** Session to address; omitted reads the foreground session. */
  readonly sessionId?: string;
}

/** Per-call options for bounded recent-turn reads. */
export interface SessionTurnsOptions extends SessionReadOptions {
  /** Maximum turns to return (default 6, capped at 16). */
  readonly maxTurns?: number;
  /** Maximum combined excerpt characters (default 16,384, capped at 32,768). */
  readonly maxCharacters?: number;
}

/**
 * The kernel capability surface available to plugin workers. Every entry maps
 * to one catalogued capability; the kernel remains the sole grant authority.
 */
export const capabilities: {
  invokeTool<T = unknown>(
    name: string,
    args?: Record<string, unknown>,
    options?: { timeoutMs?: number },
  ): Promise<T>;
  ide: {
    /** Invokes a read-only IDE tool. Requires the `ide.query` manifest capability. */
    query<T = unknown>(
      name: IdeQueryToolName,
      args?: Record<string, unknown>,
      options?: { timeoutMs?: number },
    ): Promise<T>;
  };
  skills: {
    publish(
      entries: SkillGeneration[],
      options?: { timeoutMs?: number },
    ): Promise<void>;
  };
  workspace: {
    /** Lists the workspace root and every healthy mounted project root. Requires the
     * `workspace.read` manifest capability. */
    getRoots(options?: WorkspaceCallOptions): Promise<WorkspaceRoots>;
    /** Describes one workspace URI; a missing path reports `{ exists: false }`. */
    stat(uri: string, options?: WorkspaceCallOptions): Promise<WorkspaceStat>;
    /** Lists a bounded directory subtree. Depth defaults to 1 and is capped at 4;
     * entries default to 128 and are capped at 512. */
    listEntries(
      uri: string,
      options?: WorkspaceCallOptions & { readonly maxDepth?: number; readonly maxEntries?: number },
    ): Promise<WorkspaceListing>;
    /** Reads bounded UTF-8 text. The kernel defaults to 64 KiB and caps reads at 256 KiB. */
    readText(
      uri: string,
      options?: WorkspaceCallOptions & { readonly maxBytes?: number },
    ): Promise<WorkspaceText>;
  };
  model: {
    /** Runs one bounded, tool-free auxiliary completion. Requires `model.complete`;
     * defaults to a 35-second outer timeout so the kernel's 30-second model budget reports
     * `model_timeout`. */
    complete(
      request: ModelCompleteRequest,
      options?: { readonly timeoutMs?: number },
    ): Promise<ModelCompleteResult>;
  };
  session: {
    /** Reads bounded metadata for the current or addressed session. Requires `session.read`. */
    getMetadata(
      options?: SessionReadOptions,
    ): Promise<SessionMetadata>;
    /** Reads sanitized recent turns for the current or addressed session. Requires `session.read`. */
    getRecentTurns(
      options?: SessionTurnsOptions,
    ): Promise<SessionTurns>;
  };
  memory: {
    /** Lists notes in one scope. Requires `memory.read`. */
    list(scope: "user" | "project", options?: { readonly timeoutMs?: number }): Promise<MemoryList>;
    /** Finds one note by scope and id. Requires `memory.read`. */
    find(
      scope: "user" | "project",
      id: string,
      options?: { readonly timeoutMs?: number },
    ): Promise<MemoryNote>;
    /** Creates or replaces one note. Requires `memory.write`. */
    write(
      scope: "user" | "project",
      input: MemoryWriteInput,
      options?: { readonly timeoutMs?: number },
    ): Promise<MemoryNote>;
    /** Deletes one note by scope and id. Requires `memory.write`. */
    delete(
      scope: "user" | "project",
      id: string,
      options?: { readonly timeoutMs?: number },
    ): Promise<MemoryDeleteResult>;
  };
} = {
  /** Invokes one script-callable kernel tool (the same registry REPL scripts
   * reach through `maieutics.tools.invoke`) and returns its structured result
   * envelope (`{status: "ok", value}` / `{status: "error", ...}`). */
  invokeTool<T = unknown>(
    name: string,
    args?: Record<string, unknown>,
    options?: { timeoutMs?: number },
  ): Promise<T> {
    return callCapability<T>("tools.invoke", { tool: name, arguments: args ?? {} }, options);
  },

  ide: {
    query<T = unknown>(
      name: IdeQueryToolName,
      args?: Record<string, unknown>,
      options?: { timeoutMs?: number },
    ): Promise<T> {
      return callCapability<T>("ide.query", { tool: name, arguments: args ?? {} }, options);
    },
  },

  skills: {
    /** Replaces this plugin's published skill set (ADR 0039 stage 3). The
     * entries merge into the plugin's catalog contribution below its
     * declarative roots and generated part; an empty array clears the
     * published set. Requires the `skills.publish` manifest capability. */
    publish(
      entries: SkillGeneration[],
      options?: { timeoutMs?: number },
    ): Promise<void> {
      return callCapability<void>("skills.publish", entries, options);
    },
  },

  workspace: {
    getRoots(options?: WorkspaceCallOptions): Promise<WorkspaceRoots> {
      return callCapability<WorkspaceRoots>("workspace.read", {
        method: "getRoots",
      }, options);
    },

    stat(uri: string, options?: WorkspaceCallOptions): Promise<WorkspaceStat> {
      return callCapability<WorkspaceStat>("workspace.read", {
        method: "stat",
        uri,
      }, options);
    },

    listEntries(
      uri: string,
      options?: WorkspaceCallOptions & { readonly maxDepth?: number; readonly maxEntries?: number },
    ): Promise<WorkspaceListing> {
      return callCapability<WorkspaceListing>("workspace.read", {
        method: "listEntries",
        uri,
        ...(options?.maxDepth === undefined ? {} : { maxDepth: options.maxDepth }),
        ...(options?.maxEntries === undefined ? {} : { maxEntries: options.maxEntries }),
      }, options);
    },

    readText(
      uri: string,
      options?: WorkspaceCallOptions & { readonly maxBytes?: number },
    ): Promise<WorkspaceText> {
      return callCapability<WorkspaceText>("workspace.read", {
        method: "readText",
        uri,
        ...(options?.maxBytes === undefined ? {} : { maxBytes: options.maxBytes }),
      }, options);
    },
  },

  model: {
    complete(
      request: ModelCompleteRequest,
      options?: { readonly timeoutMs?: number },
    ): Promise<ModelCompleteResult> {
      return callCapability<ModelCompleteResult>("model.complete", request, {
        timeoutMs: options?.timeoutMs ?? MODEL_COMPLETE_CAPABILITY_TIMEOUT_MS,
      });
    },
  },

  session: {
    getMetadata(
      options?: SessionReadOptions,
    ): Promise<SessionMetadata> {
      return callCapability<SessionMetadata>("session.read", {
        method: "getMetadata",
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
      }, options);
    },

    getRecentTurns(
      options?: SessionTurnsOptions,
    ): Promise<SessionTurns> {
      return callCapability<SessionTurns>("session.read", {
        method: "getRecentTurns",
        ...(options?.sessionId === undefined ? {} : { sessionId: options.sessionId }),
        ...(options?.maxTurns === undefined ? {} : { maxTurns: options.maxTurns }),
        ...(options?.maxCharacters === undefined ? {} : { maxCharacters: options.maxCharacters }),
      }, options);
    },
  },

  memory: {
    list(
      scope: "user" | "project",
      options?: { readonly timeoutMs?: number },
    ): Promise<MemoryList> {
      return callCapability<MemoryList>("memory.read", { method: "list", scope }, options);
    },

    find(
      scope: "user" | "project",
      id: string,
      options?: { readonly timeoutMs?: number },
    ): Promise<MemoryNote> {
      return callCapability<MemoryNote>("memory.read", { method: "find", scope, id }, options);
    },

    write(
      scope: "user" | "project",
      input: MemoryWriteInput,
      options?: { readonly timeoutMs?: number },
    ): Promise<MemoryNote> {
      return callCapability<MemoryNote>("memory.write", {
        method: "write",
        scope,
        input: {
          ...(input.id === undefined ? {} : { id: input.id }),
          text: input.text,
        },
      }, options);
    },

    delete(
      scope: "user" | "project",
      id: string,
      options?: { readonly timeoutMs?: number },
    ): Promise<MemoryDeleteResult> {
      return callCapability<MemoryDeleteResult>("memory.write", {
        method: "delete",
        scope,
        id,
      }, options);
    },
  },
};

export function defineExtensionPoint<K extends ExtensionPointName>(
  name: K,
  impl: ExtensionPointInput<K>,
): ExtensionPointImpl<K>;
export function defineExtensionPoint(
  name: string,
  impl: unknown,
): ExtensionPointImpl<ExtensionPointName> {
  // Case is not significant: the recommended spelling for newer extension
  // points is lowercase, and canonical markers are matched accordingly.
  const catalog = ExtensionPoint as Record<string, symbol>;
  const canonical = Object.keys(catalog).find((key) => key.toLowerCase() === name.toLowerCase());
  if (canonical === undefined) {
    // The kernel only scans for known markers, so this export would silently
    // never be discovered. Say so and leave it unmarked instead of attaching
    // a meaningless marker.
    console.error(
      `[maieutics] defineExtensionPoint('${name}') is not known to this kernel ` +
        `version; the export is ignored (known: ${Object.keys(ExtensionPoint).join(", ")}).`,
    );
    return impl as ExtensionPointImpl<ExtensionPointName>;
  }

  const symbol: symbol = catalog[canonical];
  const kind = typeof impl === "function" ? "function" : "object";
  if (kind === "function") {
    if (typeof impl !== "function") {
      throw new TypeError(
        `Extension point '${name}' must be a function or an object with a handler.`,
      );
    }
  } else {
    const object = impl as { handler?: unknown };
    if (typeof object.handler !== "function") {
      throw new TypeError(
        `Extension point '${name}' object must expose a handler function.`,
      );
    }
  }
  Object.defineProperty(impl, symbol, {
    value: true,
    enumerable: false,
    configurable: false,
  });
  if ((impl as unknown as Record<symbol, unknown>)[symbol] !== true) {
    throw new TypeError(
      `Extension point '${name}' marker could not be attached.`,
    );
  }
  return impl as ExtensionPointImpl<ExtensionPointName>;
}

/**
 * Declares a service extension-point identity. The element type `T` is the
 * service's original type; a provider contributes a live service instance
 * (no export, no handle) and consumers receive a `Remote<T>` proxy — every
 * method becomes a Promise-returning callable. Provided values are converted
 * to remote references automatically, whether the provider and the defining
 * worker are the same worker or different workers.
 *
 * ```ts
 * const services = defineServiceExtensionPoint<{ hello(): string }>("services");
 * provide(services, shallowRef({ hello() { return "hi"; } }));
 * // consumer: for await (const svc of values(services)) await svc.hello();
 * ```
 */
export function defineServiceExtensionPoint<T = unknown>(
  name: string,
): ExtensionPointIdentity<T> {
  return defineServiceExtensionPointReactive<T>(name);
}

// —— Actor surfaces (cross-plugin interop) ——

const ACTOR_MARKER = Symbol.for("maieutics/actor/v1/surface");

export type { RemoteActor };

/**
 * Declares an actor surface. The returned value is typed as worker-actor's
 * `Remote<T>` projection (methods → promises; non-function members → `never`),
 * which is exactly the shape a dependency's runtime stub implements, so
 * compile-time types and runtime calls agree. The surface is exposed to
 * dependencies under this plugin's canonical specifier.
 */
export function defineActor<T extends Record<string, unknown>>(
  surface: T,
): RemoteActor<T>;

/**
 * Declares a single-function actor surface: the function becomes the `call`
 * member of the surface, so consumers call it as `dep.<export>.call(...)`.
 * This lets a bare function export be converted into a dedicated export.
 */
export function defineActor<T extends (...args: unknown[]) => unknown>(
  fn: T,
): RemoteActor<{ call: T }>;

export function defineActor(
  surfaceOrFn: Record<string, unknown> | ((...args: unknown[]) => unknown),
): RemoteActor<Record<string, unknown>> {
  const surface = typeof surfaceOrFn === "function" ? { call: surfaceOrFn } : surfaceOrFn;
  for (const [name, value] of Object.entries(surface)) {
    if (typeof value !== "function") {
      throw new TypeError(
        `Actor surface member '${name}' must be a function; constants are not exposed.`,
      );
    }
  }
  Object.defineProperty(surface, ACTOR_MARKER, {
    value: true,
    enumerable: false,
    configurable: false,
  });
  return remoteActor(surface, ownSpecifier(), "actor") as RemoteActor<Record<string, unknown>>;
}

// —— Transparent services (original-type instances in collections) ——

// The service brand is an explicit marker: a `defineService`-marked value is
// converted to a remote actor reference placeholder before it enters a service
// extension point's collection. The conversion is NOT gated on the brand — a
// service extension point converts every provided value (see
// convertServiceValue) — but marking makes the intent explicit and lets a
// provider opt a value into reference semantics on a data extension point too.
const SERVICE_BRAND = "maieutics/service/v1";

/**
 * Marks an object as a service: a live instance that should be exposed across
 * workers as a remote reference rather than serialized as data. The returned
 * value is the same object (type `T` unchanged).
 *
 * On a service extension point (`defineServiceExtensionPoint`) the conversion
 * happens automatically for every provided value, so `defineService` is
 * optional there. On a data extension point it has no effect: values are
 * structured-cloned as-is.
 *
 * ```ts
 * const service = { hello(): string { return "hi"; } };
 * provide(ep, shallowRef(defineService(service))); // original instance, no export
 * ```
 */
export function defineService<T extends object>(service: T): T {
  if (typeof service !== "object" || service === null) {
    throw new TypeError("defineService() expects an object.");
  }
  (service as Record<string, unknown>)[SERVICE_BRAND] = true;
  return service;
}

/** True when `value` is a service marked with {@link defineService}. */
export function isService(value: unknown): value is object {
  return (
    typeof value === "object" &&
    value !== null &&
    (value as Record<string, unknown>)[SERVICE_BRAND] === true
  );
}

let serviceRefCount = 0;

/** Service object → its transmittable placeholder. Each service instance is
 * converted once and registered under one service surface name; repeated
 * provide/snapshot reads reuse the same placeholder instead of growing the
 * surface registry. */
let servicePlaceholderByObject = new WeakMap<object, unknown>();

/** Converts a service value to a transmittable remote reference: the service
 * becomes an actor proxy registered under a service surface name, so a
 * consumer's specifier-based acquire resolves it. Already-converted values
 * (placeholders, including services forwarded from another worker) pass
 * through unchanged; plain data also passes through unchanged. Called only for
 * service extension points, whose values are live instances by contract. */
function convertServiceValue(value: unknown): unknown {
  if (typeof value !== "object" || value === null) return value;
  if ((value as Record<string, unknown>)[CODEC_PLACEHOLDER_KEY] === ACTOR_CODEC_TAG) {
    return value;
  }
  // A received reference proxy (a service forwarded from another worker,
  // decoded at an RPC boundary) is already a remote reference — keep it as-is;
  // re-registering it under a new surface would orphan the routing identity.
  if ((value as Record<symbol, unknown>)[REF_PROXY_BRAND] === true) {
    return value;
  }
  const cached = servicePlaceholderByObject.get(value as object);
  if (cached !== undefined) return cached;
  const name = `__svc:${++serviceRefCount}`;
  // Register the service so a consumer's acquire (specifier + name) can serve
  // it; the surface is the service object itself.
  registerActorExport(name, ownSpecifier(), value);
  const proxy = remoteActor(value, ownSpecifier(), name);
  const placeholder = encodeActorValue(proxy);
  servicePlaceholderByObject.set(value as object, placeholder);
  return placeholder;
}

/**
 * Declares a dependency on another plugin's export module. Returns a lazy
 * reference proxy to the dependency's whole actor surface: `math.double(21)`
 * on the returned object triggers the worker-actor acquire against the owning
 * plugin, after which calls flow over a direct channel. `specifier` is the
 * canonical specifier of the dependency export (`@maieutics/dep/main`).
 *
 * The proxy is a single nested surface (per-export sub-proxies sharing one
 * acquire); there is no per-name runtime stub, so the dependency's export
 * names are never extracted. Compile-time types come from the real module via
 * `depActor<T>` — see below.
 */
export function defineDependency(specifier: string): RemoteActor<Record<string, unknown>> {
  return createDependencyStub(specifier);
}

/**
 * Typed bridge from the real dependency module to its runtime stub. The
 * runtime callable for `math.double` has the same shape
 * (`(n: number) => Promise<number>`) as the type `Remote<typeof real["math"]>`
 * gives at compile time, so bridging through `unknown` keeps the two sides in
 * agreement without any runtime extraction:
 *
 * ```ts
 * import type { math as MathSurface } from "@maieutics/dep/main";
 * const math = depActor<typeof MathSurface>("@maieutics/dep/main", "math");
 * await math.double(21); // typed, runtime stub call
 * ```
 */
export function depActor<T>(
  specifier: string,
  exportName: string,
): RemoteActor<T> {
  const surface = createDependencyStub(specifier);
  return (surface as unknown as Record<string, RemoteActor<T>>)[exportName];
}

// —— Worker-side initialization (initPluginWorker) ——

/** Host config the kernel writes into the worker's environment. */
interface WorkerInitConfig {
  /** Canonical specifier of this worker's plugin export. */
  specifier: string;
  /**
   * Actor-entry registry of the declared dependencies: the canonical specifier
   * and entry file URL of each dependency worker this plugin may call. The
   * load hook redirects only import edges that resolve to one of these.
   */
  actorEntries: readonly {
    specifier: string;
    entryUrl: string;
    /**
     * Contract identities (extension points) the dependency worker exports,
     * reported by the host from its ready frame. The load hook synthesizes
     * stub exports for these, so `import { ep } from "contract"` yields a
     * remote identity carrying the defining worker's specifier.
     */
    identities?: readonly { exportName: string; name: string; owner: string }[];
  }[];
}

let ownSpecifierValue = "";
const servingApi: Record<string, (...args: unknown[]) => unknown> = {};
let configResolve: ((config: WorkerInitConfig) => void) | undefined;
let configReject: ((error: Error) => void) | undefined;
let configPromise: Promise<WorkerInitConfig> | undefined;

function ownSpecifier(): string {
  if (ownSpecifierValue.length === 0) {
    throw new Error("The plugin worker is not initialized yet (no specifier).");
  }
  return ownSpecifierValue;
}

function awaitConfig(): Promise<WorkerInitConfig> {
  if (configPromise === undefined) {
    configPromise = new Promise<WorkerInitConfig>((resolve, reject) => {
      configResolve = resolve;
      configReject = reject;
    });
  }
  return configPromise;
}

/**
 * Initializes the plugin worker runtime. Called once from the worker entry:
 * waits for the host's per-worker config (`maieutics-config`), registers the
 * worker-actor runtime (`serveWorker`) with the actor-ref codec, wires the
 * host `init`/`dispose` control frames, and installs the load hook that
 * redirects dependency specifiers to synthesized stubs.
 */
export async function initPluginWorker(): Promise<void> {
  if (initStarted) return;
  initStarted = true;

  const scope = self as unknown as {
    addEventListener(type: string, listener: (event: MessageEvent) => void): void;
  };
  scope.addEventListener("message", (event: MessageEvent): void => {
    const frame = event.data as { type?: string; payload?: unknown };
    if (frame?.type !== "maieutics-config") return;
    const parsed = frame.payload as Partial<WorkerInitConfig>;
    if (typeof parsed.specifier !== "string" || parsed.specifier.length === 0) {
      configReject?.(new Error("The host config is missing the worker specifier."));
      return;
    }
    configResolve?.({
      specifier: parsed.specifier,
      actorEntries: Array.isArray(parsed.actorEntries) ? parsed.actorEntries : [],
    });
  });

  const config = await awaitConfig();
  ownSpecifierValue = config.specifier;
  setWorkerSpecifier(config.specifier);
  setRemoteProvide(remoteProvideImpl);
  setRemoteUnprovide(remoteUnprovideImpl);
  // Specifier-addressed acquires (decoded service references in collections)
  // route through the host's __acquire-actor frame.
  setSpecifierAcquire(postAcquireActor);
  // Service values (defineService-marked) become remote actor references; the
  // actorRefCodec encodes them to cloneable placeholders on the wire. Received
  // placeholders decode back to Remote<T> proxies.
  setValueTransformer(convertServiceValue);
  setValueUntransformer(decodeActorValue);

  // The dependency stubs need this worker's id to build routeable refIds;
  // expose the worker-actor runtime's registry to them via the global slot.
  registerControlHandler("__worker-id", (frame) => {
    if (typeof frame.refId !== "string") return;
    (globalThis as unknown as { __maieuticsWorkerId: string }).__maieuticsWorkerId = frame.refId;
  });

  installDependencyLoadHook(config.actorEntries);

  serveWorker(servingApi, {
    codecs: [actorRefCodec, collectionStreamCodec, httpCodec, reactiveRefCodec],
    onLink(link: LinkHandle): void {
      // A peer linked directly (host or another worker). Expose the flattened
      // plugin namespace over the link; the peer calls through link.rpc.
      const surface = flattenSurface(linkedSurface);
      link.serve(surface);
      link.rpc as PeerRpc<object>;
    },
  });

  // The init/dispose listener is separate from the config listener above; both
  // coexist on the same worker (serveWorker uses its own onmessage property).
  scope.addEventListener("message", (event: MessageEvent): void => {
    const frame = event.data as { type?: string; entryUrl?: string };
    if (frame?.type === "init") {
      initialize(frame.entryUrl ?? "").catch((error) => {
        scopePostMessage({
          type: "init-error",
          message: error instanceof Error ? error.message : String(error),
        });
      });
    } else if (frame?.type === "dispose") {
      disposePlugin();
    }
  });

  // Capability answers (worker → host → kernel → back). Only correlated
  // responses are consumed; the host derives the plugin identity from its own
  // worker→plugin mapping, so the frame never carries identity.
  scope.addEventListener("message", (event: MessageEvent): void => {
    const frame = event.data as {
      type?: string;
      id?: string;
      ok?: boolean;
      result?: unknown;
      code?: string;
      message?: string;
    };
    if (frame?.type !== "capability.response" || typeof frame.id !== "string") return;
    const pending = capabilityPending.get(frame.id);
    if (pending === undefined) return;
    capabilityPending.delete(frame.id);
    if (frame.ok === true) pending.resolve(frame.result);
    else {
      const reason = frame.message ?? "The capability call failed.";
      const error = new Error(
        frame.code ? `${frame.code}: ${reason}` : reason,
      ) as Error & { code?: string };
      error.code = frame.code;
      pending.reject(error);
    }
  });

  // Admission verdicts (ADR 0021 decision 9): when this worker defines a
  // contract, the host relays providers' `__admit` frames here. The hook runs
  // synchronously inside the message handler — the providing worker is parked
  // on the shared buffer. Without a hook the contract accepts everything, but
  // the verdict is always written so the provider never waits out its timeout.
  scope.addEventListener("message", (event: MessageEvent): void => {
    const frame = event.data as Partial<AdmissionRequestFrame>;
    if (frame?.type !== "__admit" || !(frame.sab instanceof SharedArrayBuffer)) {
      return;
    }
    answerAdmission(admissionMailboxFor(frame.sab), () =>
      evaluateAdmissionHook(frame.ep ?? "", {
        extensionPoint: frame.ep ?? "",
        providerSpecifier: contributorPrefix(frame.providerKey ?? ""),
        providerModule: frame.providerModule ?? "",
        existingProviders: existingContributorPrefixes(frame.ep ?? ""),
      }));
  });
}

let initStarted = false;

interface InitFrame {
  type: "init";
  entryUrl: string;
}

let linkedSurface: Record<string, unknown> = {};

async function initialize(entryUrl: string): Promise<void> {
  if (entryUrl.length === 0) {
    throw new Error("The init frame is missing the plugin entry URL.");
  }
  installCancelListener();
  const namespace = (await import(entryUrl)) as Record<string, unknown>;
  linkedSurface = namespace;
  setNamespaceSurface(namespace);
  scanExports(namespace);
  // serveWorker resolved methods at call time through the api object; the
  // extension points are known only after init, so repopulate the object now.
  for (const key of Object.keys(servingApi)) delete servingApi[key];
  for (const [name, impl] of extensionPoints) {
    const invoke = (request: unknown): unknown => {
      const raw = typeof impl === "function"
        ? (impl as (context: unknown) => unknown)(request)
        : (impl as { handler(context: unknown): unknown }).handler(request);
      // A handler returning an AsyncIterable must be passed through untouched:
      // awaiting it would flatten the stream into an object and break the
      // worker-actor iterable codec. Only promise values are awaited.
      if (raw instanceof Promise) return raw;
      return raw;
    };
    if (name === "Command" || name === "ContextProvider" || name === "ResourceProvider") {
      servingApi[name] = async (request: unknown) => {
        if (
          !request || typeof request !== "object" || !("callId" in request) ||
          typeof request.callId !== "string"
        ) {
          throw new TypeError("invalid_provider_call");
        }
        const { callId, ...context } = request;
        const { signal } = startCall(callId);
        try {
          signal.throwIfAborted();
          const value = await invoke({ ...context, signal });
          signal.throwIfAborted();
          return value;
        } finally {
          finishCall(callId);
        }
      };
    } else servingApi[name] = invoke;
  }
  // Internal host hook: a declared dependency provider stopped; drop its remote
  // contributions. Exposed on the RPC surface because the host notifies through
  // the worker-actor channel (a bare postMessage frame would be ignored by the
  // worker runtime's onmessage dispatcher).
  servingApi["__maieuticsProviderDead"] = (specifier: unknown): void => {
    if (typeof specifier !== "string") return;
    removeContributionsByProvider(specifier);
    // ADR 0035: the provider will be restarted on demand — cached stubs and
    // pending acquires against the dead instance must be invalidated so the
    // next dependency call re-acquires from the restarted worker.
    invalidateDependencyStubs(specifier);
  };
  scopePostMessage({
    type: "ready",
    specifier: ownSpecifierValue,
    extensionPoints: [...extensionPoints.keys()],
    // Contract identities (export key + extension point name + defining module
    // URL) are reported to the host so dependency workers can synthesize stub
    // identity exports for them (stub identity replacement).
    contractIdentities: [...contractExportIdentities],
  });
}

function scanExports(namespace: Record<string, unknown>): void {
  const extensions = new Map<string, unknown>();
  const actors = new Map<string, object>();
  const contractExports: ContractExportIdentity[] = [];
  for (const [name, value] of Object.entries(namespace)) {
    if (typeof value === "function" || (typeof value === "object" && value !== null)) {
      for (
        const [extensionName, symbol] of Object.entries(ExtensionPoint as Record<string, symbol>)
      ) {
        if ((value as Record<symbol, unknown>)[symbol] === true) {
          if (extensions.has(extensionName)) {
            // The registry is keyed by extension point, so a second export claiming the
            // same point would silently replace the first. Say so instead: a carrier
            // module declares at most one export per extension point.
            console.error(
              `[maieutics] More than one export declares the '${extensionName}' extension point; ` +
                `'${name}' replaces the earlier one.`,
            );
          }
          extensions.set(extensionName, value);
        }
      }
      // Reactive (contract-mode) extension point identities: bind the defining
      // worker specifier and register a remote collection actor under the
      // extension point's name so providers in other workers can route their
      // contributions to this worker's collection. Identities are not host
      // callable, so they stay out of extensionPoints (the servingApi surface).
      // The surface is keyed by the identity name (what providers address), not
      // the export key, so `provide(ep, ...)` on an imported identity routes
      // here regardless of the local export spelling.
      if (isExtensionPoint(value)) {
        bindDefiningWorker(value, ownSpecifierValue);
        const identityName = value.name;
        extensionPointIdentities.set(identityName, value);
        contractExports.push({
          exportName: name,
          name: identityName,
          owner: value.owner,
          serviceKind: value.serviceKind,
        });
        registerActorExport(identityName, ownSpecifierValue, collectionActorSurface(identityName));
      }
      if ((value as Record<symbol, unknown>)[ACTOR_MARKER] === true) actors.set(name, value);
    }
  }
  extensionPoints = extensions;
  contractExportIdentities = contractExports;
  for (const [name, surface] of actors) {
    // The defineActor proxy exposes the real surface via __surface so the
    // owner can flatten it (a Proxy cannot be Object.entries-enumerated).
    const realSurface = (surface as { __surface?: object }).__surface ?? surface;
    registerActorExport(name, ownSpecifierValue, realSurface);
  }
}

/**
 * The remote collection actor surface exposed by the defining worker for one
 * extension point. Providers in other workers acquire this surface (via the
 * dependency stub under the extension point's name) and call `add` to
 * contribute; `changes` streams the aggregated collection snapshots.
 *
 * The surface carries a marker so the acquire router prefers ordinary actor
 * surfaces when a worker exports both an actor and a collection under the
 * same specifier.
 */
const COLLECTION_SURFACE_MARKER = Symbol.for("maieutics/extensionPoint/v1/collectionSurface");

/** One remote contribution tracked by the defining worker: the local shallowRef
 * plus the pull-loop stop, so `remove`/dispose can withdraw it. */
interface RemoteContribution {
  registration: ProviderRegistration<unknown>;
  stop: () => void;
}

/** Remote contributions by extension point name, keyed by provider identity
 * (the acquiring worker's refId prefix serves as the per-provider key; one
 * provider contributes once per extension point). */
const remoteContributions = new Map<string, Map<string, RemoteContribution>>();

/**
 * The contributing worker's canonical specifier: everything before the last
 * `:` of a provider key (`<specifier>:<uuid>`). Specifiers never contain `:`
 * (they are `<plugin>/<entrypoint>`), so the split is unambiguous.
 */
function contributorPrefix(providerKey: string): string {
  const cut = providerKey.lastIndexOf(":");
  return cut === -1 ? providerKey : providerKey.slice(0, cut);
}

/**
 * Specifiers of the contract's current live contributors — the aggregate's
 * `existingProviders` view for admission hooks (ADR 0021 decision 9). Remote
 * contributions come from the provider keys; a local contribution is this
 * worker itself.
 */
function existingContributorPrefixes(name: string): string[] {
  const prefixes = new Set<string>();
  for (const key of remoteContributions.get(name)?.keys() ?? []) {
    prefixes.add(contributorPrefix(key));
  }
  try {
    const identity = lookupIdentity(name);
    if (identity !== undefined && providerCount(identity) > 0) {
      prefixes.add(ownSpecifier());
    }
  } catch {
    // Pre-init (no specifier): local providers cannot exist yet.
  }
  return [...prefixes];
}

/** The provider identity of an incoming contribution: the caller's worker id
 * prefix from the acquire refId (rewritten by the host to the owner id, but
 * the original holder prefix survives in the frame's refId — see below). */
let remoteContributionCounter = 0;

function collectionActorSurface(name: string): object {
  return {
    [COLLECTION_SURFACE_MARKER]: true,
    add(
      initial: unknown,
      changes: AsyncIterable<unknown>,
      providerKey?: string,
    ): Promise<void> {
      const ep = lookupIdentity(name);
      if (ep === undefined) return Promise.resolve();
      applyRemoteContribution(ep, initial, changes, providerKey);
      return Promise.resolve();
    },
    remove(providerKey?: string): Promise<void> {
      const ep = lookupIdentity(name);
      if (ep === undefined) return Promise.resolve();
      if (providerKey === undefined) {
        removeAllRemoteContributions(name);
      } else {
        removeRemoteContribution(name, providerKey);
      }
      return Promise.resolve();
    },
    changes(): AsyncIterable<unknown[]> {
      const ep = lookupIdentity(name);
      // Mark the stream so the collection-stream codec transports its elements
      // through the registry (services arrive as Remote<T> proxies, not
      // structured-clone failures).
      return ep === undefined
        ? emptyAsyncIterable()
        : markCollectionStream(subscribe(ep) as AsyncIterable<unknown[]>);
    },
  };
}

/** True when a registered surface is a remote collection actor. */
export function isCollectionSurface(surface: object): boolean {
  return (surface as Record<symbol, unknown>)[COLLECTION_SURFACE_MARKER] === true;
}

function lookupIdentity(name: string): ExtensionPointIdentity | undefined {
  return extensionPointIdentities.get(name);
}

function emptyAsyncIterable<T>(): AsyncIterable<T> {
  return {
    async *[Symbol.asyncIterator](): AsyncIterator<T> {
      // never yields
    },
  };
}

/** Applies a remote provider's contribution to the local collection: register
 * the initial value, then keep pulling the change stream and updating the
 * shallowRef. The pull loop runs independently of any consumer so the producer's
 * values stream continuously; the shallowRef stays registered until the provider's
 * stream ends (undefined values simply drop the contribution from snapshots).
 *
 * `providerKey` identifies the contributing provider (a client-generated id)
 * so a later `remove`/`unprovide` can withdraw exactly this contribution and a
 * repeated `add` with the same key replaces the previous contribution instead
 * of stacking duplicates.
 *
 * The loop must never throw outward: a failed/ended stream unregisters the
 * contribution (the provider is gone or the channel closed). */
function applyRemoteContribution(
  extensionPoint: ExtensionPointIdentity,
  initial: unknown,
  changes: AsyncIterable<unknown>,
  providerKey?: string,
): void {
  const name = extensionPoint.name;
  const key = providerKey ?? `remote:${++remoteContributionCounter}`;
  // Replace a previous contribution from the same provider (idempotent add).
  removeRemoteContribution(name, key);

  const value = shallowRef<unknown | undefined>(initial as unknown | undefined);
  const registration = provide(extensionPoint, value as ReactiveValue<unknown | undefined>);
  let stopped = false;
  const stop = (): void => {
    if (stopped) return;
    stopped = true;
    unprovide(registration);
    const byName = remoteContributions.get(name);
    if (byName?.get(key)?.registration === registration) {
      byName.delete(key);
      if (byName.size === 0) remoteContributions.delete(name);
    }
  };
  // Merge into the existing per-name map instead of replacing it: replacing
  // would drop references to contributions registered under other keys, whose
  // signals would linger unremovable in the collection.
  const byName = remoteContributions.get(name) ?? new Map<string, RemoteContribution>();
  byName.set(key, { registration, stop });
  remoteContributions.set(name, byName);

  void (async () => {
    try {
      const iterator = changes[Symbol.asyncIterator]();
      while (!stopped) {
        const next = await iterator.next();
        if (stopped) return;
        if (next.done) return stop();
        value.value = next.value as unknown | undefined;
      }
    } catch {
      // The provider's stream ended or was abandoned; withdraw the contribution.
      stop();
    }
  })();
}

/** Withdraws the remote contribution identified by `providerKey`, stopping its
 * pull loop and unregistering its shallowRef from the collection. */
function removeRemoteContribution(name: string, providerKey: string): void {
  const byName = remoteContributions.get(name);
  if (byName === undefined) return;
  byName.get(providerKey)?.stop();
}

/** Withdraws every contribution whose providerKey carries `providerSpecifier`
 * as its prefix (the provider worker is dead or stopped). Each withdrawal also
 * releases one served channel so the host's reference count follows. */
function removeContributionsByProvider(providerSpecifier: string): void {
  const prefix = `${providerSpecifier}:`;
  for (const byName of remoteContributions.values()) {
    for (const [key, contribution] of byName) {
      if (key.startsWith(prefix)) {
        contribution.stop();
        notifyRefReleased(providerSpecifier);
      }
    }
  }
}

/** Withdraws every remote contribution of one extension point. */
function removeAllRemoteContributions(name: string): void {
  const byName = remoteContributions.get(name);
  if (byName === undefined) return;
  for (const contribution of byName.values()) contribution.stop();
}

/** Routes provide() to the defining worker's remote collection. The providerKey
 * (generated on the providing side) identifies this contribution so a later
 * unprovide can withdraw exactly it. */
async function remoteProvideImpl(
  specifier: string,
  name: string,
  initial: unknown,
  changes: AsyncIterable<unknown>,
  providerKey: string,
): Promise<void> {
  const stub = createDependencyStub(specifier, name);
  const collection = (stub as unknown as Record<string, unknown>)[name] as {
    add(
      initial: unknown,
      changes: AsyncIterable<unknown>,
      providerKey: string,
    ): Promise<void>;
  };
  await collection.add(initial, markCollectionStream(changes), providerKey);
}

/** Routes unprovide() of a remote contribution back to the defining worker,
 * which withdraws the contribution by providerKey. */
async function remoteUnprovideImpl(
  specifier: string,
  name: string,
  providerKey: string,
): Promise<void> {
  const stub = createDependencyStub(specifier, name);
  const collection = (stub as unknown as Record<string, unknown>)[name] as {
    remove(providerKey: string): Promise<void>;
  };
  await collection.remove(providerKey);
}

let extensionPoints = new Map<string, unknown>();
const extensionPointIdentities = new Map<string, ExtensionPointIdentity>();

/** One contract identity exported by this worker's entry module: the export
 * key (what a dependency imports), the extension point name (what providers
 * address), the defining module URL (the identity's owner), and the element
 * kind (data or service) so imported identities carry the same category. */
interface ContractExportIdentity {
  readonly exportName: string;
  readonly name: string;
  readonly owner: string;
  readonly serviceKind: "data" | "service";
}

/** Contract identities reported in the ready frame; cleared on dispose. */
let contractExportIdentities: ContractExportIdentity[] = [];

function disposePlugin(): void {
  // Stop every remote pull loop; each stop unregisters its contribution.
  for (const byName of remoteContributions.values()) {
    for (const contribution of byName.values()) contribution.stop();
  }
  remoteContributions.clear();
  clearActorExports();
  // Forget converted service placeholders: their surfaces were just cleared,
  // so a re-init must convert fresh (the previous placeholders would route to
  // surfaces that no longer exist).
  servicePlaceholderByObject = new WeakMap();
  extensionPoints.clear();
  extensionPointIdentities.clear();
  contractExportIdentities = [];
  linkedSurface = {};
  clearNamespaceSurface();
  for (const close of closeHandlers) close();
  closeHandlers.length = 0;
}

/** Registered close hooks (link cleanup etc.) run on dispose. */
const closeHandlers: Array<() => void> = [];

// —— Dependency stubs (the load hook + lazy acquire) ——

/** The SDK entry URL, used by synthesized stubs to import the acquire machinery. */
const SDK_ENTRY_URL = import.meta.url;

const stubBySpecifier = new Map<string, RemoteActor<Record<string, unknown>>>();
/** Per-stub invalidation hooks: drop the dead instance so the next dependency
 * call re-acquires from the restarted provider (ADR 0035). */
const stubInvalidators = new Map<string, () => void>();

function invalidateDependencyStubs(providerSpecifier: string): void {
  for (const key of [...stubBySpecifier.keys()]) {
    if (key === providerSpecifier || key.startsWith(`${providerSpecifier}\u0000`)) {
      stubBySpecifier.delete(key);
    }
  }

  for (const [key, invalidate] of [...stubInvalidators]) {
    if (key === providerSpecifier || key.startsWith(`${providerSpecifier}\u0000`)) {
      invalidate();
      stubInvalidators.delete(key);
    }
  }
}

/**
 * The runtime stub for one dependency specifier: a single lazy surface whose
 * members are method proxies sharing one acquire. `math.double(21)` on the
 * returned object flattens to a call of method `double` over the acquired
 * channel — the same shape `Remote<typeof real["math"]>` gives at compile
 * time. No export names are extracted anywhere; the surface is shape-agnostic.
 * The refId embeds this worker's id and a fresh counter; the main thread maps
 * the specifier to the owner and answers with `__serve-actor` /
 * `__ref-acquired`.
 */
export function createDependencyStub(
  specifier: string,
): RemoteActor<Record<string, unknown>>;
/**
 * Internal: a stub whose acquire targets a specific named surface of the
 * dependency worker (the remote collection of one extension point) instead of
 * its default actor surface. The name rides on the acquire frame so the owner
 * serves exactly that surface. Each named stub is cached independently, so a
 * worker can hold both the default surface and one named collection per
 * extension point.
 */
export function createDependencyStub(
  specifier: string,
  surfaceName: string,
): RemoteActor<Record<string, unknown>>;
export function createDependencyStub(
  specifier: string,
  surfaceName?: string,
): RemoteActor<Record<string, unknown>> {
  const cacheKey = surfaceName === undefined ? specifier : `${specifier}\u0000${surfaceName}`;
  const existing = stubBySpecifier.get(cacheKey);
  if (existing) return existing;

  let workerIdPrefix = globalWorkerId();
  let refId = "";
  const queue: Array<{
    method: string;
    args: unknown[];
    resolve: (value: unknown) => void;
    reject: (reason: unknown) => void;
  }> = [];
  let materialized: RemoteActor<Record<string, unknown>> | undefined;

  // One acquire per specifier; every member proxy routes through it.
  const acquireAndCall = (
    method: string,
    args: unknown[],
  ): Promise<unknown> => {
    if (materialized) {
      return (materialized as unknown as Record<
        string,
        (...a: unknown[]) => Promise<unknown>
      >)[method](...args);
    }
    if (refId.length === 0) {
      refId = `${workerIdPrefix}:${specifier}:${++dependencyCallCount}`;
    }
    postAcquireActor(specifier, refId, surfaceName);
    return new Promise<unknown>((resolve, reject) => {
      queue.push({ method, args, resolve, reject });
    });
  };

  const surface = new Proxy({} as RemoteActor<Record<string, unknown>>, {
    get(_target, prop) {
      if (prop === "then") return undefined;
      if (prop === "dispose") {
        return () => {
          stubBySpecifier.delete(cacheKey);
          notifyRefReleased(specifier);
          (materialized as { dispose?(): Promise<void> } | undefined)?.dispose?.();
          return Promise.resolve();
        };
      }
      if (typeof prop === "string") {
        // A member proxy for one export of the dependency. Calling
        // `math.double(21)` reaches here with prop === "math"; the member's own
        // method calls forward through the shared acquire as "math.double" —
        // the same flattened method name the owner serves over the channel.
        const member = new Proxy({} as Record<string, (...a: unknown[]) => Promise<unknown>>, {
          get(_m, method) {
            if (method === "then") return undefined;
            if (method === "dispose") {
              return () => acquireAndCall(`${String(prop)}.dispose`, []);
            }
            if (typeof method === "string") {
              return (...args: unknown[]) => {
                const p = acquireAndCall(`${String(prop)}.${method}`, args);
                // A method may return an AsyncIterable over the wire; attach a
                // lazy iterator so `for await` works exactly like worker-actor's
                // Remote<T> projection (the first next() awaits the acquire and
                // iterates the resolved stream). Ordinary single-value methods
                // are unaffected: nobody for-await's them.
                attachLazyIterator(p);
                return p;
              };
            }
            return undefined;
          },
        });
        return member;
      }
      return undefined;
    },
  });
  stubBySpecifier.set(cacheKey, surface);
  stubInvalidators.set(cacheKey, () => {
    // The dead provider's instance is gone: drop it and re-arm the acquire so
    // the next dependency call starts the restarted provider fresh (ADR 0035).
    materialized = undefined;
    refId = "";
    for (const pending of queue.splice(0)) {
      pending.reject(
        new Error(`Dependency '${specifier}' is restarting; retry the call.`),
      );
    }
  });

  // The worker id arrives via the standard worker-actor frame; the surface's
  // first call before that would use the placeholder prefix, so re-route any
  // already-built refId when the id lands.
  registerControlHandler("__worker-id", (frame) => {
    if (typeof frame.refId !== "string") return;
    workerIdPrefix = frame.refId;
    if (refId.length === 0) return;
    const separator = refId.indexOf(":");
    if (separator <= 0) return;
    refId = `${workerIdPrefix}${refId.slice(separator)}`;
  });

  // Acquire completion: the main thread handed this worker the other end of
  // the owner↔holder channel. Materialize the real proxy and flush queued calls.
  registerControlHandler("__ref-acquired", (frame) => {
    if (frame.port === undefined || frame.refId !== refId) {
      return;
    }
    const channel = connectChannel(frame.port);
    const registry = getActiveRegistry();
    if (registry) registry.registerChannel(channel);
    const real = createRefProxyForStub(channel, registry);
    materialized = real;
    // Defer the flush one microtask: the owner's __serve-ref handler binds its
    // channel in the same message-dispatch turn; a same-turn send on the fresh
    // port pair is still delivered (MessagePort queues), but this keeps the
    // trace ordering deterministic.
    const calls = queue.splice(0);
    for (const call of calls) {
      queueMicrotask(() => {
        (real as unknown as Record<string, (...a: unknown[]) => Promise<unknown>>)[
          call.method
        ](...call.args).then(call.resolve, call.reject);
      });
    }
  });

  return surface;
}

function globalWorkerId(): string {
  return (globalThis as unknown as { __maieuticsWorkerId?: string }).__maieuticsWorkerId ??
    "w?";
}

/** Posts the Maieutics acquire request; the host's router answers with __serve-actor/__ref-acquired.
 * An optional name addresses a specific surface (a remote collection) instead
 * of the worker's default actor surface. */
function postAcquireActor(specifier: string, refId: string, name?: string): void {
  (self as unknown as { postMessage(m: unknown): void }).postMessage({
    type: "__acquire-actor",
    specifier,
    refId,
    ...(name === undefined ? {} : { name }),
  });
}

/** Tells the host one served channel for `specifier` went away (ADR 0035):
 * the host counts open channels as references, so a release lets it reclaim
 * an otherwise-idle provider worker. */
function notifyRefReleased(specifier: string): void {
  (self as unknown as { postMessage(m: unknown): void }).postMessage({
    type: "__ref-released",
    specifier,
  });
}

let dependencyCallCount = 0;

/** The stub's received channels must join the worker's registry for failAll cleanup. */
function createRefProxyForStub(
  channel: ReturnType<typeof connectChannel>,
  registry: DecodeContext["registry"] | undefined,
): RemoteActor<Record<string, unknown>> {
  const pending = new Map<number, {
    resolve: (value: unknown) => void;
    reject: (reason: unknown) => void;
  }>();
  let nextCallId = 1;
  let closed = false;
  channel.onMessage((message) => {
    const frame = message as {
      type?: string;
      id?: number;
      ok?: boolean;
      value?: unknown;
      error?: { name: string; message: string; stack?: string };
    };
    if (frame?.type !== "result") return;
    const call = pending.get(frame.id ?? -1);
    if (!call) return;
    pending.delete(frame.id ?? -1);
    if (frame.ok) {
      // The value arrives encoded (an AsyncIterable return travels as an
      // iterable-codec placeholder with a MessagePort); decode it through the
      // worker-actor registry so the caller gets a real local stream, exactly
      // like actor_ref's createRefProxy does.
      call.resolve(registry ? registry.decode(frame.value) : frame.value);
    } else {
      call.reject(new Error(frame.error?.message ?? "Actor call failed"));
    }
  });
  const proxy = new Proxy({} as RemoteActor<Record<string, unknown>>, {
    get(_target, prop) {
      if (prop === "then") return undefined;
      if (prop === "dispose") {
        return () => {
          if (!closed) {
            closed = true;
            channel.close();
            for (const call of pending.values()) call.reject(new Error("Actor reference disposed"));
            pending.clear();
          }
          return Promise.resolve();
        };
      }
      if (typeof prop === "string") {
        return (...args: unknown[]) => {
          if (closed) return Promise.reject(new Error("Actor reference is disposed"));
          return new Promise<unknown>((resolve, reject) => {
            const id = nextCallId++;
            pending.set(id, { resolve, reject });
            try {
              const transfer: Transferable[] = [];
              channel.send(
                {
                  type: "call",
                  id,
                  method: prop,
                  args: registry ? registry.encode(args, transfer) as unknown[] : args,
                },
                transfer,
              );
            } catch (error) {
              reject(error);
            }
          });
        };
      }
      return undefined;
    },
  });
  return proxy;
}

/**
 * Load hook: intercepts declared dependency specifiers inside the worker's
 * module graph and serves a synthesized stub that binds every known export to
 * a remote callable. The import map used for `deno check`/editors resolves the
 * same specifiers to the real module (compile-time `Remote<T>`); this hook is
 * the only runtime resolver.
 */
/**
 * Load hook: intercepts import edges inside the worker's module graph that
 * resolve to a registered actor entry, and serves a synthesized stub whose
 * default export is the lazy acquire surface. Only edges that hit the
 * registry (two-way match below) are redirected; every other import —
 * local files, third-party jsr/npm packages — passes through unchanged. The
 * import map used for `deno check`/editors resolves the same specifiers to
 * the real module (compile-time `Remote<T>`); this hook is the only runtime
 * resolver.
 *
 * The two-way match covers the forms a consumer may write:
 *   - canonical: the raw specifier, normalized (strip `jsr:` prefix, strip the
 *     `@version` segment after the package name) equals a registry specifier;
 *   - resolved: `nextResolve` (which applies the import map) yields a URL that
 *     equals a registry entry URL (import-map aliases, relative paths, ...).
 *
 * Two invariants this hook's shape depends on:
 *   - The unconditional `load` handler is load-bearing: static import edges of
 *     runtime-loaded modules reach the `resolve` hook only while a `load` hook
 *     is installed. Removing the pass-through `load` handler silently breaks
 *     the stub redirect for static imports.
 *   - The `resolve` fallback must stay a pass-through to `nextResolve`. Never
 *     rewrite bare aliases to `jsr:`/`npm:` specifiers here: the hooks
 *     pipeline cannot decline URLs it cannot load, and its registry
 *     concretization is permission-gated and un-declinable (bare aliases
 *     belong to the process import map, which the kernel materializes — see
 *     docs/plugin-import-resolution.md §5.1).
 */
function installDependencyLoadHook(
  actorEntries: readonly {
    specifier: string;
    entryUrl: string;
    identities?: readonly { exportName: string; name: string; owner: string }[];
  }[],
): void {
  const canonical = new Map(
    actorEntries.map((entry) => [normalizeSpecifier(entry.specifier), entry.specifier]),
  );
  const entryUrls = new Map(
    actorEntries.map((entry) => [normalizeFileUrl(entry.entryUrl), entry.specifier]),
  );
  // Contract identities per dependency specifier, used to synthesize stub
  // identity exports (stub identity replacement).
  const identitiesBySpecifier = new Map(
    actorEntries
      .filter((entry) => (entry.identities?.length ?? 0) > 0)
      .map((entry) => [entry.specifier, entry.identities!]),
  );
  // node:module is CJS; registerHooks is Deno's implemented (sync) form of
  // Node's registerHooks. `import` is hoisted to module top level (fine: the
  // worker runs after the SDK module finished evaluating).
  const { registerHooks } = importNodeModuleHooks();
  registerHooks({
    resolve(specifier: string, context: unknown, nextResolve: (s: string, c: unknown) => unknown) {
      // The stub is keyed by the registered canonical specifier, so the
      // acquire routes to the right owner regardless of the consumer's import
      // form (jsr: prefix, version segment, import-map alias).
      const canonicalSpecifier = canonical.get(normalizeSpecifier(specifier));
      if (canonicalSpecifier !== undefined) {
        return { url: stubUrl(canonicalSpecifier), shortCircuit: true };
      }
      const resolved = nextResolve(specifier, context) as { url: string };
      const byUrl = entryUrls.get(normalizeFileUrl(resolved.url));
      if (byUrl !== undefined) {
        return { url: stubUrl(byUrl), shortCircuit: true };
      }
      return resolved;
    },
    load(url: string, context: unknown, nextLoad: (u: string, c: unknown) => unknown) {
      // Record the module URL before its top-level code runs so
      // defineExtensionPoint can read the defining module from the loader
      // (CURRENT_MODULE). This runs for every module, even with no actor
      // entries, which is why the hook installs unconditionally.
      (globalThis as Record<symbol, unknown>)[CURRENT_MODULE] = url;
      if (url.startsWith(STUB_SCHEME)) {
        const specifier = decodeURIComponent(url.slice(STUB_SCHEME.length));
        return {
          format: "module",
          source: stubSource(specifier, identitiesBySpecifier.get(specifier)),
          shortCircuit: true,
        };
      }
      return nextLoad(url, context);
    },
  });
}

const STUB_SCHEME = "maieutics-stub:";

function stubUrl(specifier: string): string {
  return `${STUB_SCHEME}${encodeURIComponent(specifier)}`;
}

/**
 * Normalizes a specifier to its canonical comparison form: strip a `jsr:`
 * prefix and the `@version` segment between the package name and the first
 * subpath (`jsr:@scope/name@0.1/subpath` → `@scope/name/subpath`). Import-map
 * aliases and relative paths are left as-is; they are covered by the URL match.
 */
function normalizeSpecifier(specifier: string): string {
  let value = specifier.startsWith("jsr:") ? specifier.slice(4) : specifier;
  // jsr specifier shape: `@scope/name@version/subpath`. The version `@` is
  // the second `@` (after the leading scope `@`); strip from it up to the
  // next `/` (the subpath start). `@scope/name@0.1/main` → `@scope/name/main`.
  const at = value.indexOf("@", 1);
  const slashAfterVersion = at === -1 ? -1 : value.indexOf("/", at + 1);
  if (at > 0 && slashAfterVersion !== -1) {
    value = value.slice(0, at) + value.slice(slashAfterVersion);
  }
  return value;
}

/** Normalizes a file URL for comparison (resolves `/tmp` → `/private/tmp` symlinks). */
function normalizeFileUrl(url: string): string {
  if (!url.startsWith("file://")) return url;
  try {
    return new URL(url).href;
  } catch {
    return url;
  }
}

function importNodeModuleHooks(): { registerHooks(hooks: unknown): void } {
  // eslint-disable-next-line @typescript-eslint/no-var-requires
  // deno-lint-ignore no-explicit-any
  const nodeModule = (globalThis as any).process?.getBuiltinModule?.("node:module") ??
    // Deno exposes node: built-ins as static imports; fall back to a no-op
    // when the runtime lacks the hooks API (never in the supported matrix).
    { registerHooks: () => {} };
  return nodeModule as { registerHooks(hooks: unknown): void };
}

function stubSource(
  specifier: string,
  identities?: readonly {
    exportName: string;
    name: string;
    owner: string;
    serviceKind?: "data" | "service";
  }[],
): string {
  // The stub imports the SDK entry module for the acquire machinery: the
  // plugin module graph shares the SDK instance with the worker entry (Deno
  // caches modules by URL per worker), so no re-initialization occurs, and the
  // load hook is installed in this same graph, so the SDK import resolves
  // normally. The default export is the single lazy surface; contract
  // identities of the dependency are exported by their export name as remote
  // identities (stub identity replacement), so `import { ep } from "contract"`
  // yields the identity with the defining worker's specifier.
  const identityExports = (identities ?? []).map((identity) => {
    const value = `createRemoteIdentity(${JSON.stringify(identity.name)}, ${
      JSON.stringify(identity.owner)
    }, ${JSON.stringify(specifier)}, ${JSON.stringify(identity.serviceKind ?? "data")})`;
    return `export const ${identity.exportName} = ${value};`;
  });
  return `
import { createDependencyStub, createRemoteIdentity } from ${JSON.stringify(SDK_ENTRY_URL)};
export default createDependencyStub(${JSON.stringify(specifier)});
${identityExports.join("\n")}
`;
}

function scopePostMessage(message: unknown): void {
  (self as unknown as { postMessage(m: unknown): void }).postMessage(message);
}

// —— Link peer surface (flattened namespace) ——

export { flattenSurface };

// —— Collection stream transport ——

export { collectionStreamCodec, markCollectionStream } from "./collection_stream.ts";

// —— Reactive extension points ——

export {
  collection,
  createRemoteIdentity,
  CURRENT_MODULE,
  defineReactiveExtensionPoint,
  isExtensionPoint,
  isLocalExtensionPoint,
  isRemoteExtensionPoint,
  provide,
  providerCount,
  snapshot,
  subscribe,
  unprovide,
  values,
};
export type {
  CollectionStream,
  CollectionValue,
  ExtensionPointIdentity,
  ProviderRegistration,
  ReactiveValue,
  Remote,
};
export {
  computed,
  effectScope,
  getCurrentScope,
  isProxy,
  isReactive,
  isReadonly,
  isRef,
  markRaw,
  onScopeDispose,
  reactive,
  readonly,
  ref,
  shallowReactive,
  shallowReadonly,
  shallowRef,
  toRaw,
  toRef,
  toRefs,
  unref,
  watch,
} from "./reactive.ts";
export { evaluateAdmissionHook, setAdmissionHook } from "./reactive.ts";
export type { AdmissionContext, AdmissionHook } from "./admission.ts";
export { http, HTTP_AGGREGATOR_SPECIFIER } from "./http.ts";
export { httpCodec } from "./http_codec.ts";

export type { ComputedRef, EffectScope, Ref, ShallowRef, WatchHandle } from "./vue_reactivity.ts";

export { MaximumReactiveQueueLength, ReactiveSubscriptionError } from "./reactive.ts";

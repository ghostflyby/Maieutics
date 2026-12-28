import {
  defineServiceExtensionPoint as defineServiceExtensionPointReactive,
  type ExtensionPointIdentity,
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
  /** Requires approval of UserPromptSubmit under inspections.agentHooks. */
  readonly UserPromptSubmit: symbol;
  /** Requires approval of TurnStop under inspections.agentHooks. */
  readonly TurnStop: symbol;
  /** Provider declaration for dynamic PromptTemplate expansion. */
  readonly PromptTemplate: symbol;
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
  readonly ToolPresenter: symbol;
  readonly ArtifactPresenter: symbol;
} = {
  McpDiscover: Symbol.for(`${NAMESPACE}/mcp.discover`),
  McpAdjust: Symbol.for(`${NAMESPACE}/mcp.adjust`),
  PluginEvent: Symbol.for(`${NAMESPACE}/plugin.event`),
  AgentToolPreInvoke: Symbol.for(`${NAMESPACE}/agent.tools.preInvoke`),
  AgentToolPostInvoke: Symbol.for(`${NAMESPACE}/agent.tools.postInvoke`),
  UserPromptSubmit: Symbol.for(`${NAMESPACE}/agent.userPromptSubmit`),
  TurnStop: Symbol.for(`${NAMESPACE}/agent.turnStop`),
  PromptTemplate: Symbol.for(`${NAMESPACE}/prompt.template`),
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
  ToolPresenter: Symbol.for(`${NAMESPACE}/tool.presenter`),
  ArtifactPresenter: Symbol.for(`${NAMESPACE}/artifact.presenter`),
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
  /** Read-only resolved settings for this plugin. */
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
  /** Read-only resolved settings for this plugin. */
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
  /** Read-only resolved settings for this plugin. */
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

/** Context for one dynamic `PromptTemplate` expansion. */
export interface PromptTemplateContext {
  /** Template name requested by the user (the leading slash removed). */
  readonly name: string;
  /** Decoded name=value arguments supplied by the user. */
  readonly arguments: Readonly<Record<string, string>>;
  /** Addressed session identifier. */
  readonly sessionId: string;
  /** Active workspace root, or `null` when no workspace is bound. */
  readonly workspaceRoot: string | null;
  /** Read-only resolved settings for this plugin. */
  readonly options: Readonly<Record<string, unknown>>;
}

/** The expanded user text returned by a `PromptTemplate` provider. */
export type PromptTemplateResult = string | {
  /** Expanded user text. */
  readonly text: string;
};

/** Object-form `PromptTemplate` provider input. */
export interface PromptTemplateObjectInput {
  /** Expands one dynamic template invocation into user text. */
  handler(
    context: PromptTemplateContext,
  ): PromptTemplateResult | Promise<PromptTemplateResult>;
}

/** Object-form `PromptTemplate` export. */
export interface PromptTemplateObject extends PromptTemplateObjectInput {
  /** Marks this export as a `PromptTemplate` provider. */
  readonly [ExtensionPoint.PromptTemplate]: true;
}

/** Handler signature for a `PromptTemplate` export. */
export type PromptTemplateFunctionInput = (
  context: PromptTemplateContext,
) => PromptTemplateResult | Promise<PromptTemplateResult>;

/** Callable-form `PromptTemplate` export. */
export type PromptTemplateFunction = PromptTemplateFunctionInput & {
  /** Marks this export as a `PromptTemplate` provider. */
  readonly [ExtensionPoint.PromptTemplate]: true;
};

/** Input accepted by `defineExtensionPoint("PromptTemplate", ...)`. */
export type PromptTemplateInput = PromptTemplateObjectInput | PromptTemplateFunctionInput;
/** The marked `PromptTemplate` extension-point export. */
export type PromptTemplate = PromptTemplateObject | PromptTemplateFunction;

/** Context sent to a `UserPromptSubmit` policy hook. */
export interface UserPromptSubmitContext {
  /** Stable identifier of the logical user submission. */
  readonly submissionId: string;
  /** Addressed session identifier. */
  readonly sessionId: string;
  /** Present only with inspections.userInputRead or inspections.contentReadAll. */
  readonly text?: string;
  /** Name of the prompt template that produced the turn, when expanded from one. */
  readonly templateName?: string | null;
  /** Number of attachment references carried by the submission. */
  readonly attachmentCount: number;
  /** Active workspace root, or `null` when no workspace is bound. */
  readonly workspaceRoot: string | null;
  /** Read-only resolved settings for this plugin. */
  readonly options: Readonly<Record<string, unknown>>;
}

/** Monotonic decision returned by a `UserPromptSubmit` policy hook. */
export type UserPromptSubmitDecision =
  | {
    /** Allows the submission to proceed. */
    readonly decision: "allow";
    /** Optional bounded user-role context appended before admission. */
    readonly additionalUserContext?: string;
  }
  | {
    /** Rejects the submission without starting a run. */
    readonly decision: "deny";
    /** Optional bounded reason shown to the user. */
    readonly reason?: string;
  };

/** Context sent to a `TurnStop` completion verification hook. */
export interface TurnStopContext {
  /** Session whose run is being verified. */
  readonly sessionId: string;
  /** Run being verified. */
  readonly runId: string;
  /** Whether the run is the root turn or a subagent run. */
  readonly runKind: "root" | "subagent";
  /** Zero-based number of continuations already requested in this run. */
  readonly continuationAttempt: number;
  /** Maximum continuations configured for this run. */
  readonly maxContinuations: number;
  /** Present only with inspections.assistantOutputRead or inspections.contentReadAll. */
  readonly assistantText?: string;
  /** Distinct tool names invoked during the run, in first-use order. */
  readonly toolsInvoked: readonly string[];
  /** Active workspace root, or `null` when no workspace is bound. */
  readonly workspaceRoot: string | null;
  /** Read-only resolved settings for this plugin. */
  readonly options: Readonly<Record<string, unknown>>;
}

/** Decision returned by a `TurnStop` verification hook. */
export type TurnStopDecision =
  | {
    /** Accepts the assistant response for commit. */
    readonly decision: "accept";
  }
  | {
    /** Requests another in-run model pass with bounded feedback. */
    readonly decision: "continue";
    /** Feedback appended as a synthetic user message. */
    readonly feedback: string;
    /** Optional short reason shown by frontends. */
    readonly reason?: string;
  };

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

// —— Inline tool and artifact presenters ——

/** Tone of a compact inline presentation badge. */
export type ToolPresentationBadgeTone = "neutral" | "info" | "success" | "warning" | "error";

/** Compact status badge rendered on a tool row. */
export interface ToolPresentationBadge {
  /** Short badge label (at most 64 characters). */
  readonly label: string;
  /** Semantic badge tone. */
  readonly tone: ToolPresentationBadgeTone;
}

/** One bounded declarative block inside an inline tool card. */
export type ToolPresentationBlock =
  | {
    /** Markdown text block. */ readonly kind: "markdown"; /** Bounded Markdown source. */
    readonly text: string;
  }
  | {
    /** Key-value rows block. */
    readonly kind: "keyValue";
    /** Ordered key-value entries. */
    readonly items: readonly {
      /** Entry key. */ readonly key: string; /** Entry value. */
      readonly value: string;
    }[];
  }
  | {
    /** Grid table block. */
    readonly kind: "table";
    /** Column headers. */
    readonly columns: readonly string[];
    /** Row cell values. */
    readonly rows: readonly (readonly string[])[];
    /** Whether rows were truncated by the producer. */
    readonly truncated?: boolean;
  }
  | {
    /** Unified diff block. */
    readonly kind: "diff";
    /** Diff target path. */
    readonly path: string;
    /** Unified diff text. */
    readonly unified: string;
    /** Whether the diff was truncated by the producer. */
    readonly truncated?: boolean;
  }
  | {
    /** Source code block. */
    readonly kind: "code";
    /** Optional language hint. */
    readonly language?: string;
    /** Source code text. */
    readonly code: string;
    /** Whether the source was truncated by the producer. */
    readonly truncated?: boolean;
  };

/** Reference to a sandboxed interactive component presenter. */
export interface ToolComponentReference {
  /** Declared component presenter name. */
  readonly presenter: string;
  /** JSON-serializable props passed to the component. */
  readonly props: Readonly<Record<string, unknown>>;
  /** Optional comm correlation identifier. */
  readonly commId?: string;
}

/** Bounded declarative inline presentation attached to a tool response. */
export interface ToolInlinePresentation {
  /** Short one-line summary shown on the collapsed tool header (<= 200 characters). */
  readonly summary?: string;
  /** Optional status badge tone and label. */
  readonly badge?: ToolPresentationBadge;
  /** Bounded declarative blocks rendered inline inside the tool card. */
  readonly blocks?: readonly ToolPresentationBlock[];
  /** Optional MIME display bundle rendered by the host output renderer. */
  readonly display?: Readonly<Record<string, unknown>>;
  /** Optional interactive presenter reference (Tier 2). */
  readonly component?: ToolComponentReference;
}

/** Result wrapper a tool handler may return to attach a presentation envelope. */
export interface ToolResult<T = unknown> {
  /** Model-visible JSON-serializable value. */
  readonly value: T;
  /** Optional presentation forwarded only to the frontend presentation stream. */
  readonly presentation?: ToolInlinePresentation;
}

/** Request passed to a ToolPresenter export for an external tool result. */
export interface ToolPresenterRequest {
  /** Executed tool name. */
  readonly toolName: string;
  /** Detached tool arguments. */
  readonly arguments: unknown;
  /** Final tool result envelope. */
  readonly result: unknown;
  /** Owning Agent session identifier, when available. */
  readonly sessionId?: string;
  /** Owning Agent tool call identifier, when available. */
  readonly callId?: string;
}

/** Function signature of a worker ToolPresenter export. */
export type ToolPresenterDispatch = (
  request: ToolPresenterRequest,
) => ToolInlinePresentation | null | undefined | Promise<ToolInlinePresentation | null | undefined>;

/** Object form of a ToolPresenter export. */
export interface ToolPresenterObjectInput {
  /** Computes the inline presentation for one external tool result. */
  handler: (
    request: ToolPresenterRequest,
  ) =>
    | ToolInlinePresentation
    | null
    | undefined
    | Promise<ToolInlinePresentation | null | undefined>;
}
/** Marked object ToolPresenter implementation. */
export interface ToolPresenterObject extends ToolPresenterObjectInput {
  /** Extension point marker. */
  readonly [ExtensionPoint.ToolPresenter]: true;
}
/** Marked function ToolPresenter implementation. */
export type ToolPresenterFunction =
  & ((
    request: ToolPresenterRequest,
  ) =>
    | ToolInlinePresentation
    | null
    | undefined
    | Promise<ToolInlinePresentation | null | undefined>)
  & {
    /** Extension point marker. */
    readonly [ExtensionPoint.ToolPresenter]: true;
  };
/** Function form input of a ToolPresenter export. */
export interface ToolPresenterFunctionInput {
  /** Extension point marker. */
  readonly [ExtensionPoint.ToolPresenter]: true;
}
/** Input accepted by defineExtensionPoint for ToolPresenter. */
export type ToolPresenterInput =
  | ToolPresenterObjectInput
  | ((
    request: ToolPresenterRequest,
  ) =>
    | ToolInlinePresentation
    | null
    | undefined
    | Promise<ToolInlinePresentation | null | undefined>);
/** Marked ToolPresenter implementation. */
export type ToolPresenter = ToolPresenterObject | ToolPresenterFunction;

/** Request passed to an ArtifactPresenter export for one assistant reply block. */
export interface ArtifactPresenterRequest {
  /** MIME type of the rendered artifact, when MIME-driven. */
  readonly mimeType?: string;
  /** Fenced code language, when fence-driven. */
  readonly fenceLanguage?: string;
  /** Raw artifact source text. */
  readonly source: string;
  /** Requested color theme. */
  readonly theme?: string;
  /** Maximum accepted source bytes. */
  readonly maxBytes: number;
  /** Optional session attribution metadata. */
  readonly sessionId?: string;
  /** Optional interaction attribution metadata. */
  readonly interactionId?: string;
  /** Optional message attribution metadata. */
  readonly messageId?: string;
}

/** Result returned by an ArtifactPresenter export. */
export interface ArtifactPresenterResult {
  /** Sanitized HTML fragment. */
  readonly html?: string;
  /** Sanitized SVG fragment. */
  readonly svg?: string;
  /** Markdown fallback fragment. */
  readonly markdown?: string;
  /** Structured presentation blocks fallback. */
  readonly blocks?: readonly ToolPresentationBlock[];
  /** Plain-text fallback shown when rendering degrades. */
  readonly plainTextFallback?: string;
}

/** Function signature of a worker ArtifactPresenter export. */
export type ArtifactPresenterDispatch = (
  request: ArtifactPresenterRequest,
) =>
  | ArtifactPresenterResult
  | null
  | undefined
  | Promise<ArtifactPresenterResult | null | undefined>;

/** Object form of an ArtifactPresenter export. */
export interface ArtifactPresenterObjectInput {
  /** Renders one bounded artifact block. */
  handler: (
    request: ArtifactPresenterRequest,
  ) =>
    | ArtifactPresenterResult
    | null
    | undefined
    | Promise<ArtifactPresenterResult | null | undefined>;
}
/** Marked object ArtifactPresenter implementation. */
export interface ArtifactPresenterObject extends ArtifactPresenterObjectInput {
  /** Extension point marker. */
  readonly [ExtensionPoint.ArtifactPresenter]: true;
}
/** Marked function ArtifactPresenter implementation. */
export type ArtifactPresenterFunction =
  & ((
    request: ArtifactPresenterRequest,
  ) =>
    | ArtifactPresenterResult
    | null
    | undefined
    | Promise<ArtifactPresenterResult | null | undefined>)
  & {
    /** Extension point marker. */
    readonly [ExtensionPoint.ArtifactPresenter]: true;
  };
/** Function form input of an ArtifactPresenter export. */
export interface ArtifactPresenterFunctionInput {
  /** Extension point marker. */
  readonly [ExtensionPoint.ArtifactPresenter]: true;
}
/** Input accepted by defineExtensionPoint for ArtifactPresenter. */
export type ArtifactPresenterInput =
  | ArtifactPresenterObjectInput
  | ((
    request: ArtifactPresenterRequest,
  ) =>
    | ArtifactPresenterResult
    | null
    | undefined
    | Promise<ArtifactPresenterResult | null | undefined>);
/** Marked ArtifactPresenter implementation. */
export type ArtifactPresenter = ArtifactPresenterObject | ArtifactPresenterFunction;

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
  | {
    readonly outcome: "ok";
    readonly value: unknown;
    readonly presentation?: ToolInlinePresentation;
  }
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
  /** Read-only resolved settings for this plugin. */
  readonly options: Readonly<Record<string, unknown>>;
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

/** Optional controlled output replacement returned by an `AgentToolPostInvoke` hook. */
export type AgentToolPostInvokeResult =
  | void
  | {
    /** Keeps the previous valid envelope. */
    readonly action: "keep";
  }
  | {
    /** Replaces the envelope before spillover and observation. */
    readonly action: "replace";
    /** Replacement envelope validated by the kernel. */
    readonly result: unknown;
    /** Optional bounded note for diagnostics. */
    readonly note?: string;
  };

/** Session opening is delivered once, at the first admitted turn. */
export type SessionLifecycleContext =
  & Omit<AgentEventIdentity, "runId">
  & {
    /** Owning run identifier; absent for session-scoped manual compaction. */
    readonly runId?: string | null;
  }
  & (
    | { readonly event: "created" | "resumed" | "forked" | "turn.beforeSubmit" }
    | { readonly event: "turn.completed"; readonly status: "succeeded" | "failed" | "cancelled" }
    | {
      /** A child run started. */
      readonly event: "subagent.started";
      /** Child session identifier. */
      readonly childSessionId: string;
      /** Child run identifier. */
      readonly childRunId: string;
      /** Optional child profile name. */
      readonly profile?: string | null;
    }
    | {
      /** A child run settled. */
      readonly event: "subagent.settled";
      /** Child session identifier. */
      readonly childSessionId: string;
      /** Child run identifier. */
      readonly childRunId: string;
      /** Terminal child status label. */
      readonly status: string;
      /** Optional child profile name. */
      readonly profile?: string | null;
    }
    | {
      /** History compaction is about to summarize older turns. */
      readonly event: "compaction.before";
      /** Compaction trigger label. */
      readonly trigger: string;
      /** Committed turn count before compaction. */
      readonly turnCount: number;
      /** Number of older turns to summarize. */
      readonly cutoffTurns: number;
      /** Number of turns kept verbatim. */
      readonly retainedTurns: number;
    }
    | {
      /** History compaction committed its summary. */
      readonly event: "compaction.after";
      /** Compaction trigger label. */
      readonly trigger: string;
      /** Number of older turns summarized. */
      readonly summarizedTurns: number;
      /** Number of turns retained after compaction, including the summary. */
      readonly retainedTurns: number;
      /** Character length of the generated summary. */
      readonly summaryCharacters: number;
    }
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
    : K extends "UserPromptSubmit" ? UserPromptSubmitContext
    : K extends "TurnStop" ? TurnStopContext
    : K extends "PromptTemplate" ? PromptTemplateContext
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
    : K extends "ToolPresenter" ? ToolPresenterRequest
    : K extends "ArtifactPresenter" ? ArtifactPresenterRequest
    : ToolPostInvokeContext;
  input: K extends "McpDiscover" ? McpDiscoverInput
    : K extends "McpAdjust" ? McpAdjustInput
    : K extends "PluginEvent" ? PluginEventInput
    : K extends "AgentToolPreInvoke"
      ? LifecycleHandler<AgentToolContext, AgentToolPreInvokeDecision>
    : K extends "AgentToolPostInvoke"
      ? LifecycleHandler<AgentToolResultContext, AgentToolPostInvokeResult>
    : K extends "UserPromptSubmit"
      ? LifecycleHandler<UserPromptSubmitContext, UserPromptSubmitDecision>
    : K extends "TurnStop" ? LifecycleHandler<TurnStopContext, TurnStopDecision>
    : K extends "PromptTemplate" ? PromptTemplateInput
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
    : K extends "ToolPresenter" ? ToolPresenterInput
    : K extends "ArtifactPresenter" ? ArtifactPresenterInput
    : ToolPostInvokeInput;
  impl: K extends "McpDiscover" ? McpDiscover
    : K extends "McpAdjust" ? McpAdjust
    : K extends "PluginEvent" ? PluginEvent
    : K extends "AgentToolPreInvoke"
      ? LifecycleHandler<AgentToolContext, AgentToolPreInvokeDecision> & {
        readonly [ExtensionPoint.AgentToolPreInvoke]: true;
      }
    : K extends "AgentToolPostInvoke"
      ? LifecycleHandler<AgentToolResultContext, AgentToolPostInvokeResult> & {
        readonly [ExtensionPoint.AgentToolPostInvoke]: true;
      }
    : K extends "UserPromptSubmit"
      ? LifecycleHandler<UserPromptSubmitContext, UserPromptSubmitDecision> & {
        readonly [ExtensionPoint.UserPromptSubmit]: true;
      }
    : K extends "TurnStop" ? LifecycleHandler<TurnStopContext, TurnStopDecision> & {
        readonly [ExtensionPoint.TurnStop]: true;
      }
    : K extends "PromptTemplate" ? PromptTemplate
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
    : K extends "ToolPresenter" ? ToolPresenter
    : K extends "ArtifactPresenter" ? ArtifactPresenter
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

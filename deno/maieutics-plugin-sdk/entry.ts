/**
 * Plugin author entry (`@maieutics/plugin-sdk`, the `.` export).
 *
 * Aggregates the APIs a plugin needs to declare extension points, contribute
 * values to collections, and call dependency actors — the SDK's main usage
 * intent — in one import. Worker runtime bootstrap (`initPluginWorker`), the
 * cross-worker codecs, and the reactive-injection hooks are NOT exposed here;
 * they live on the `./runtime`, `./interop`, and `./reactive` paths
 * respectively.
 *
 * ```ts
 * import {
 *   defineActor,
 *   defineExtensionPoint,
 *   defineServiceExtensionPoint,
 *   provide,
 *   shallowRef,
 *   depActor,
 * } from "@maieutics/plugin-sdk";
 * ```
 */

// —— Extension point declarations (host extension points + service identities) ——

export {
  defineExtensionPoint,
  defineService,
  defineServiceExtensionPoint,
  isService,
} from "./mod.ts";

// —— Model-callable tools (schema + handler in one declaration) ——

export { defineTool, schema, ToolError, toolResult } from "./tools.ts";

// —— Scriptable model providers (Tier 2) and dynamic provider auth ——

export { defineChatProvider } from "./mod.ts";

// —— Actor surfaces and dependency interop ——

export { defineActor, defineDependency, depActor } from "./mod.ts";

// —— Reactive collections: provide / consume / subscribe ——

export {
  collection,
  isExtensionPoint,
  isLocalExtensionPoint,
  isRemoteExtensionPoint,
  markCollectionStream,
  provide,
  providerCount,
  snapshot,
  subscribe,
  unprovide,
  values,
} from "./mod.ts";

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

// —— Plugin HTTP root (ADR 0021) ——

export {
  evaluateAdmissionHook,
  http,
  HTTP_AGGREGATOR_SPECIFIER,
  httpCodec,
  setAdmissionHook,
} from "./mod.ts";
export type { AdmissionContext, AdmissionHook } from "./mod.ts";

// —— Built-in extension point markers ——

export { ExtensionPoint } from "./mod.ts";

// —— Kernel capability surface (ADR 0020 §7.2; deny-by-default) ——

export { callCapability, capabilities } from "./mod.ts";
export type { IdeQueryToolName } from "./mod.ts";

// —— Types ——

export type {
  CollectionStream,
  CollectionValue,
  ExtensionPointIdentity,
  ExtensionPointImpl,
  ExtensionPointInput,
  ExtensionPointName,
  ProviderRegistration,
  ReactiveValue,
  Remote,
  RemoteActor,
} from "./mod.ts";
export type {
  AgentEventIdentity,
  AgentToolContext,
  AgentToolPostInvokeResult,
  AgentToolPreInvokeDecision,
  AgentToolResultContext,
  ChatProvider,
  ChatProviderChunk,
  ChatProviderContent,
  ChatProviderContext,
  ChatProviderHandler,
  ChatProviderMessage,
  ChatProviderRequest,
  ChatProviderTool,
  CommandRequest,
  CommandResult,
  CompactionPrompt,
  CompactionPromptContext,
  CompactionPromptEntry,
  CompactionPromptFunction,
  CompactionPromptFunctionInput,
  CompactionPromptInput,
  CompactionPromptObject,
  CompactionPromptObjectInput,
  ContextProviderRequest,
  ContextProviderResult,
  DiscoverContext,
  McpAdjust,
  McpAdjustContext,
  McpAdjustedTool,
  McpAdjustFunction,
  McpAdjustFunctionInput,
  McpAdjustInput,
  McpAdjustObject,
  McpAdjustObjectInput,
  McpAdjustServer,
  McpDiscover,
  McpDiscoverFunction,
  McpDiscoverFunctionInput,
  McpDiscoverInput,
  McpDiscoverObject,
  McpDiscoverObjectInput,
  McpDiscovery,
  MemoryDeleteResult,
  MemoryList,
  MemoryNote,
  MemoryWriteInput,
  ModelCompleteRequest,
  ModelCompleteResult,
  ModelProviderAuth,
  ModelProviderAuthContext,
  ModelProviderAuthResult,
  PluginEvent,
  PluginEventContext,
  PluginEventFunction,
  PluginEventFunctionInput,
  PluginEventInput,
  PluginEventObject,
  PluginEventObjectInput,
  PluginToolApprovalScope,
  PromptPhaseName,
  PromptTemplate,
  PromptTemplateContext,
  PromptTemplateFunction,
  PromptTemplateFunctionInput,
  PromptTemplateInput,
  PromptTemplateObject,
  PromptTemplateObjectInput,
  PromptTemplateResult,
  ResourceProviderRequest,
  ResourceProviderResult,
  SessionLifecycleContext,
  SessionMetadata,
  SessionReadOptions,
  SessionTitle,
  SessionTitleContext,
  SessionTitleFunction,
  SessionTitleFunctionInput,
  SessionTitleInput,
  SessionTitleObject,
  SessionTitleObjectInput,
  SessionTitleResult,
  SessionTurn,
  SessionTurns,
  SessionTurnsOptions,
  SkillGeneration,
  Skills,
  SkillsContext,
  SkillsFunction,
  SkillsFunctionInput,
  SkillsInput,
  SkillsObject,
  SkillsObjectInput,
  SystemPrompt,
  SystemPromptApplicability,
  SystemPromptContext,
  SystemPromptEntry,
  SystemPromptFunction,
  SystemPromptFunctionInput,
  SystemPromptInput,
  SystemPromptObject,
  SystemPromptObjectInput,
  SystemPromptOutputTarget,
  ToolHookDecision,
  ToolInvokeContext,
  ToolPostInvoke,
  ToolPostInvokeContext,
  ToolPostInvokeFunction,
  ToolPostInvokeFunctionInput,
  ToolPostInvokeInput,
  ToolPostInvokeObject,
  ToolPostInvokeObjectInput,
  ToolPreInvoke,
  ToolPreInvokeFunction,
  ToolPreInvokeFunctionInput,
  ToolPreInvokeInput,
  ToolPreInvokeObject,
  ToolPreInvokeObjectInput,
  TurnStopContext,
  TurnStopDecision,
  UserPromptSubmitContext,
  UserPromptSubmitDecision,
  WorkspaceCallOptions,
  WorkspaceListEntry,
  WorkspaceListing,
  WorkspaceRoot,
  WorkspaceRoots,
  WorkspaceStat,
  WorkspaceText,
} from "./mod.ts";

export type {
  InferShape,
  Tool,
  ToolCallContext,
  ToolOptions,
  ToolResult,
  ToolSchema,
} from "./tools.ts";
export type {
  ArtifactPresenter,
  ArtifactPresenterFunction,
  ArtifactPresenterFunctionInput,
  ArtifactPresenterInput,
  ArtifactPresenterObject,
  ArtifactPresenterObjectInput,
  ArtifactPresenterRequest,
  ArtifactPresenterResult,
  ToolComponentReference,
  ToolInlinePresentation,
  ToolPresentationBadge,
  ToolPresentationBadgeTone,
  ToolPresentationBlock,
  ToolPresenter,
  ToolPresenterFunction,
  ToolPresenterFunctionInput,
  ToolPresenterInput,
  ToolPresenterObject,
  ToolPresenterObjectInput,
  ToolPresenterRequest,
} from "./mod.ts";
export type { ToolAnnotations } from "./tools.ts";
export type {
  ToolCallRequest,
  ToolDefinitionPayload,
  ToolDescribeRequest,
  ToolDispatch,
  ToolImplementation,
  ToolImplementationInput,
  ToolRequest,
  ToolResponse,
} from "./mod.ts";

export type { ComputedRef, EffectScope, Ref, ShallowRef, WatchHandle } from "./vue_reactivity.ts";

export { MaximumReactiveQueueLength, ReactiveSubscriptionError } from "./reactive.ts";

// Explicit state capabilities; the Actor codec is registered by the plugin runtime.
export { ReactiveRefError, shareRef } from "./reactive_ref.ts";
export type { ReactiveRef, ReactiveRefStatus } from "./reactive_ref.ts";

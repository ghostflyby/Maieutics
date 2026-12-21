/// <reference path="../../vue-shims.d.ts" />
/// <reference lib="dom" />
/// <reference lib="dom.iterable" />
import { createApp, h, ref } from "vue";
import { type ApiManagementHost, ApiManagementView } from "../../maieutics-ui/mod.ts";
import { localize } from "./localization.ts";
import type {
  ChatGptAccountsResponse,
  ChatGptLoginFlowStatus,
  ChatGptLoginStart,
  EndpointProbe,
  ModelDiscoveryGroup,
  ProviderConfigSnapshot,
  ProviderProfileBatchRequest,
  ProviderProfileUpsertRequest,
  ProviderSourceUpsertRequest,
} from "../../maieutics-frontend/frontendProtocol.ts";
import type {
  ProvidersRpcMethod,
  ProvidersRpcResponse,
  ProvidersTab,
  ProvidersViewConfig,
} from "../providersProtocol.ts";

declare function acquireVsCodeApi(): {
  postMessage(value: unknown): void;
};

const vscode = acquireVsCodeApi();
const configElement = document.getElementById("configuration");
const config = JSON.parse(configElement?.textContent ?? "{}") as ProvidersViewConfig;

let nextRequestId = 0;
const pending = new Map<
  string,
  { resolve: (value: unknown) => void; reject: (reason: Error) => void }
>();

function call<T>(
  method: ProvidersRpcMethod,
  params?: Record<string, unknown>,
  signal?: AbortSignal,
): Promise<T> {
  if (signal?.aborted) {
    return Promise.reject(new DOMException("Aborted", "AbortError"));
  }
  const id = `r${++nextRequestId}`;
  return new Promise<T>((resolve, reject) => {
    const onAbort = () => {
      pending.delete(id);
      reject(new DOMException("Aborted", "AbortError"));
    };
    signal?.addEventListener("abort", onAbort, { once: true });
    pending.set(id, {
      resolve: (value) => {
        signal?.removeEventListener("abort", onAbort);
        resolve(value as T);
      },
      reject: (reason) => {
        signal?.removeEventListener("abort", onAbort);
        reject(reason);
      },
    });
    vscode.postMessage({
      version: 1,
      generation: config.generation,
      id,
      method,
      ...(params !== undefined ? { params } : {}),
    });
  });
}

const initialTab = ref<ProvidersTab>(config.initialTab || "chatgpt");

globalThis.addEventListener("message", (event: MessageEvent<unknown>) => {
  const data = event.data as Record<string, unknown> | null;
  if (!data || typeof data !== "object") return;
  if (data.version !== 1 || data.generation !== config.generation) return;
  if (data.event === "selectTab" && typeof data.tab === "string") {
    if (data.tab === "chatgpt" || data.tab === "providers" || data.tab === "profiles") {
      initialTab.value = data.tab;
    }
    return;
  }
  const response = data as unknown as ProvidersRpcResponse;
  const waiter = pending.get(response.id);
  if (!waiter) return;
  pending.delete(response.id);
  if (response.ok) waiter.resolve(response.result);
  else waiter.reject(new Error(response.error || "Request failed."));
});

const host: ApiManagementHost = {
  loadConfig: (signal) => call<ProviderConfigSnapshot>("loadConfig", undefined, signal),
  loadChatGpt: (signal) => call<ChatGptAccountsResponse>("loadChatGpt", undefined, signal),
  upsertSource: (sourceId: string, request: ProviderSourceUpsertRequest, signal) =>
    call<ProviderConfigSnapshot>("upsertSource", { sourceId, request }, signal),
  deleteSource: (sourceId: string, deleteProfiles: boolean, signal) =>
    call<ProviderConfigSnapshot>("deleteSource", { sourceId, deleteProfiles }, signal),
  upsertProfile: (profileId: string, request: ProviderProfileUpsertRequest, signal) =>
    call<ProviderConfigSnapshot>("upsertProfile", { profileId, request }, signal),
  batchUpdateProfiles: (request: ProviderProfileBatchRequest, signal) =>
    call<ProviderConfigSnapshot>("batchUpdateProfiles", { request }, signal),
  deleteProfile: (profileId: string, signal) =>
    call<ProviderConfigSnapshot>("deleteProfile", { profileId }, signal),
  setDefaultProfile: (profileId: string, signal) =>
    call<ProviderConfigSnapshot>("setDefaultProfile", { profileId }, signal),
  discoverModels: (sourceId: string, signal) =>
    call<readonly ModelDiscoveryGroup[]>("discoverModels", { sourceId }, signal),
  probeEndpoint: (sourceId: string, model?: string, signal?: AbortSignal) =>
    call<EndpointProbe>("probeEndpoint", { sourceId, model }, signal),
  startChatGptLogin: (mode: "pkce" | "device", account?: string, signal?: AbortSignal) =>
    call<ChatGptLoginStart>("startChatGptLogin", { mode, account }, signal),
  pollChatGptLogin: (flowId: string, signal) =>
    call<ChatGptLoginFlowStatus>("pollChatGptLogin", { flowId }, signal),
  submitChatGptCallback: (flowId: string, callbackUrl: string, signal) =>
    call<ChatGptLoginFlowStatus>("submitChatGptCallback", { flowId, callbackUrl }, signal),
  cancelChatGptLogin: (flowId: string, signal) =>
    call<void>("cancelChatGptLogin", { flowId }, signal),
  logoutChatGpt: (account: string, signal) => call<void>("logoutChatGpt", { account }, signal),
  openExternal: (url: string) => call<void>("openExternal", { url }),
  copyText: (text: string) => call<void>("copyText", { text }),
  confirm: (message: string, confirmLabel?: string) =>
    call<boolean>("confirm", { message, confirmLabel }),
  onChanged: () => {
    void call<void>("changed").catch(() => {});
  },
};

const appRoot = document.getElementById("providers-app");
if (appRoot) {
  createApp({
    render: () =>
      h(ApiManagementView, {
        host,
        localize,
        initialTab: initialTab.value,
      }),
  }).mount(appRoot);
}

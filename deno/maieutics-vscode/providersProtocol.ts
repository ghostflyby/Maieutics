export type ProvidersTab = "chatgpt" | "providers" | "profiles";

export interface ProvidersViewConfig {
  version: 1;
  generation: string;
  initialTab: ProvidersTab;
}

export type ProvidersRpcMethod =
  | "loadConfig"
  | "loadChatGpt"
  | "upsertSource"
  | "deleteSource"
  | "upsertProfile"
  | "batchUpdateProfiles"
  | "deleteProfile"
  | "setDefaultProfile"
  | "discoverModels"
  | "probeEndpoint"
  | "startChatGptLogin"
  | "pollChatGptLogin"
  | "submitChatGptCallback"
  | "cancelChatGptLogin"
  | "logoutChatGpt"
  | "openExternal"
  | "copyText"
  | "confirm"
  | "changed";

export interface ProvidersRpcRequest {
  version: 1;
  generation: string;
  id: string;
  method: ProvidersRpcMethod;
  params?: Record<string, unknown>;
}

export interface ProvidersRpcResponse {
  version: 1;
  generation: string;
  id: string;
  ok: boolean;
  result?: unknown;
  error?: string;
}

const allowedMethods = new Set<ProvidersRpcMethod>([
  "loadConfig",
  "loadChatGpt",
  "upsertSource",
  "deleteSource",
  "upsertProfile",
  "batchUpdateProfiles",
  "deleteProfile",
  "setDefaultProfile",
  "discoverModels",
  "probeEndpoint",
  "startChatGptLogin",
  "pollChatGptLogin",
  "submitChatGptCallback",
  "cancelChatGptLogin",
  "logoutChatGpt",
  "openExternal",
  "copyText",
  "confirm",
  "changed",
]);

export function readProvidersRpcRequest(
  value: unknown,
  generation: string,
): ProvidersRpcRequest | undefined {
  if (!value || typeof value !== "object" || Array.isArray(value)) return undefined;
  const record = value as Record<string, unknown>;
  if (record.version !== 1 || record.generation !== generation) return undefined;
  if (typeof record.id !== "string" || record.id.length === 0 || record.id.length > 64) {
    return undefined;
  }
  if (
    typeof record.method !== "string" ||
    !allowedMethods.has(record.method as ProvidersRpcMethod)
  ) {
    return undefined;
  }
  const params = record.params !== undefined &&
      typeof record.params === "object" &&
      record.params !== null &&
      !Array.isArray(record.params)
    ? (record.params as Record<string, unknown>)
    : undefined;
  return {
    version: 1,
    generation,
    id: record.id,
    method: record.method as ProvidersRpcMethod,
    ...(params !== undefined ? { params } : {}),
  };
}

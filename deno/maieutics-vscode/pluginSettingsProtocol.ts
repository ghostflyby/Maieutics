export interface PluginSettingsViewConfig {
  version: 1;
  generation: string;
  pluginId?: string;
}

export type PluginSettingsRpcMethod = "loadPlugins" | "savePluginSettings" | "changed";

export interface PluginSettingsRpcRequest {
  version: 1;
  generation: string;
  id: string;
  method: PluginSettingsRpcMethod;
  params?: Record<string, unknown>;
}

export interface PluginSettingsRpcResponse {
  version: 1;
  generation: string;
  id: string;
  ok: boolean;
  result?: unknown;
  error?: string;
}

const allowedMethods = new Set<PluginSettingsRpcMethod>([
  "loadPlugins",
  "savePluginSettings",
  "changed",
]);

export function readPluginSettingsRpcRequest(
  value: unknown,
  generation: string,
): PluginSettingsRpcRequest | undefined {
  if (!value || typeof value !== "object" || Array.isArray(value)) return undefined;
  const record = value as Record<string, unknown>;
  if (record.version !== 1 || record.generation !== generation) return undefined;
  if (typeof record.id !== "string" || record.id.length === 0 || record.id.length > 64) {
    return undefined;
  }
  if (
    typeof record.method !== "string" ||
    !allowedMethods.has(record.method as PluginSettingsRpcMethod)
  ) return undefined;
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
    method: record.method as PluginSettingsRpcMethod,
    ...(params !== undefined ? { params } : {}),
  };
}

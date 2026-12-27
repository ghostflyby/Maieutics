/// <reference path="../../vue-shims.d.ts" />
/// <reference lib="dom" />
/// <reference lib="dom.iterable" />
import { createApp, h, ref } from "vue";
import messages from "../../maieutics-ui/locales/en.json" with { type: "json" };
import { PluginSettingsForm, type PluginSettingsValues } from "../../maieutics-ui/mod.ts";
import type { PluginStatus } from "../../maieutics-frontend/frontendProtocol.ts";
import { localize } from "./localization.ts";
import type {
  PluginSettingsRpcMethod,
  PluginSettingsRpcResponse,
  PluginSettingsViewConfig,
} from "../pluginSettingsProtocol.ts";

declare function acquireVsCodeApi(): {
  postMessage(value: unknown): void;
};

const vscode = acquireVsCodeApi();
const configElement = document.getElementById("configuration");
const config = JSON.parse(configElement?.textContent ?? "{}") as PluginSettingsViewConfig;

let nextRequestId = 0;
const pending = new Map<
  string,
  { resolve: (value: unknown) => void; reject: (reason: Error) => void }
>();

function call<T>(
  method: PluginSettingsRpcMethod,
  params?: Record<string, unknown>,
  signal?: AbortSignal,
): Promise<T> {
  if (signal?.aborted) return Promise.reject(new DOMException("Aborted", "AbortError"));
  const id = `p${++nextRequestId}`;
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

globalThis.addEventListener("message", (event: MessageEvent<unknown>) => {
  const data = event.data as Record<string, unknown> | null;
  if (!data || typeof data !== "object") return;
  if (data.version !== 1 || data.generation !== config.generation) return;
  const response = data as unknown as PluginSettingsRpcResponse;
  const waiter = pending.get(response.id);
  if (!waiter) return;
  pending.delete(response.id);
  if (response.ok) waiter.resolve(response.result);
  else waiter.reject(new Error(response.error || localize(messages.pluginSettingSaveFailed)));
});

const appRoot = document.getElementById("plugin-settings-app");
if (appRoot) {
  createApp({
    setup() {
      const plugins = ref<PluginStatus[]>([]);
      const loading = ref(true);
      const error = ref("");
      const notice = ref("");
      const busyId = ref<string | null>(null);
      const owner = new AbortController();

      const load = async () => {
        loading.value = true;
        error.value = "";
        try {
          const response = await call<{ plugins: PluginStatus[] }>(
            "loadPlugins",
            undefined,
            owner.signal,
          );
          const available = (response.plugins ?? []).filter((plugin) =>
            (plugin.state === "Approved" || plugin.state === "BuiltIn") && plugin.settingsSchema
          );
          if (config.pluginId) {
            available.sort((left, right) =>
              left.id === config.pluginId ? -1 : right.id === config.pluginId ? 1 : 0
            );
          }
          plugins.value = available;
        } catch (failure) {
          error.value = failure instanceof Error && failure.message
            ? failure.message
            : localize(messages.pluginSettingsLoadFailed);
        } finally {
          loading.value = false;
        }
      };

      const save = async (pluginId: string, settings: PluginSettingsValues) => {
        busyId.value = pluginId;
        notice.value = "";
        try {
          await call("savePluginSettings", { pluginId, settings }, owner.signal);
          notice.value = messages.pluginSettingsSaved;
          await load();
          void call("changed").catch(() => {});
        } finally {
          busyId.value = null;
        }
      };

      void load();
      return () =>
        h("section", { class: "mui-plugin-settings-view" }, [
          h("header", { class: "mui-plugin-settings-header" }, [
            h("h1", { class: "mui-plugin-settings-title" }, localize(messages.pluginSettings)),
            h("button", {
              type: "button",
              class: "mui-button",
              onClick: () => void load(),
            }, localize(messages.pluginSettingsRefresh)),
          ]),
          error.value ? h("p", { role: "alert", class: "mui-error" }, error.value) : null,
          notice.value
            ? h("p", { role: "status", class: "mui-muted" }, localize(notice.value))
            : null,
          loading.value
            ? h("p", { role: "status", class: "mui-muted" }, localize(messages.loading))
            : null,
          !loading.value && plugins.value.length === 0
            ? h("p", { class: "mui-muted" }, localize(messages.pluginSettingsEmpty))
            : null,
          ...plugins.value.map((plugin) =>
            h("details", {
              key: plugin.id,
              class: "mui-plugin-settings-card",
              open: config.pluginId === plugin.id || plugins.value.length === 1,
            }, [
              h("summary", null, `${plugin.name} · ${plugin.id}`),
              h(PluginSettingsForm, {
                schema: plugin.settingsSchema,
                settings: plugin.settings ?? {},
                busy: busyId.value === plugin.id,
                localize,
                onSubmit: (settings: PluginSettingsValues) => save(plugin.id, settings),
              }),
            ])
          ),
        ]);
    },
  }).mount(appRoot);
}

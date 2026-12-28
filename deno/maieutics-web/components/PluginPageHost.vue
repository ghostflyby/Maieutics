<script setup lang="ts">
import { onScopeDispose, ref, watch } from "vue";
import {
  attachPluginPageBridge,
  type PluginPageBridgeHandle,
  type PluginPageTheme,
} from "../../maieutics-output-client/pluginPageBridge.ts";

const props = defineProps<{
  pluginId: string;
  name: string;
  url: string;
  sessionId: string;
  workspaceRoot?: string;
  closeLabel: string;
  fetchLease?: (path: string, signal: AbortSignal) => Promise<Response>;
  onClose: (reason: string) => void;
}>();

const frame = ref<HTMLIFrameElement>();
const lifetime = new AbortController();
let bridge: PluginPageBridgeHandle | undefined;
let themeObserver: MutationObserver | undefined;
let closed = false;

const currentHostTheme = (): PluginPageTheme => {
  const root = document.querySelector<HTMLElement>(".mweb-application");
  const mode = root?.dataset.theme ?? document.documentElement.dataset.theme;
  if (mode === "high-contrast") return "high-contrast";
  if (mode === "dark") return "dark";
  if (mode === "light") return "light";
  return globalThis.matchMedia?.("(prefers-color-scheme: dark)").matches ? "dark" : "light";
};

const teardown = (reason: string, notifyParent: boolean) => {
  if (closed) return;
  closed = true;
  themeObserver?.disconnect();
  themeObserver = undefined;
  bridge?.revoke(reason);
  bridge = undefined;
  if (!lifetime.signal.aborted) lifetime.abort(reason);
  if (notifyParent) props.onClose(reason);
};

const watchPageLease = async (
  fetchLease: (path: string, signal: AbortSignal) => Promise<Response>,
  pluginId: string,
  sessionId: string,
  workspaceRoot: string | undefined,
  signal: AbortSignal,
) => {
  const params = new URLSearchParams();
  if (workspaceRoot) params.set("workspaceRoot", workspaceRoot);
  else if (sessionId) params.set("sessionId", sessionId);
  const query = params.toString();
  const path = `/v1/plugins/${encodeURIComponent(pluginId)}/page-lease${query ? `?${query}` : ""}`;
  let response: Response;
  try {
    response = await fetchLease(path, signal);
  } catch {
    if (!signal.aborted) teardown("plugin_lease_unavailable", true);
    return;
  }
  if (!response.ok || !response.body) {
    if (!signal.aborted) teardown("plugin_approval_revoked", true);
    return;
  }
  const reader = response.body.getReader();
  const decoder = new TextDecoder();
  let buffer = "";
  try {
    while (!signal.aborted) {
      const next = await reader.read();
      if (next.done) break;
      buffer += decoder.decode(next.value, { stream: true });
      const blocks = buffer.split("\n\n");
      buffer = blocks.pop() ?? "";
      for (const block of blocks) {
        if (block.includes("event: revoked")) {
          teardown("plugin_approval_revoked", true);
          return;
        }
      }
    }
    if (!signal.aborted) teardown("plugin_approval_revoked", true);
  } catch {
    if (!signal.aborted) teardown("plugin_lease_disconnected", true);
  } finally {
    await reader.cancel().catch(() => {});
    reader.releaseLock();
  }
};

watch(
  frame,
  (element) => {
    themeObserver?.disconnect();
    themeObserver = undefined;
    bridge?.dispose();
    bridge = undefined;
    if (!element || closed) return;

    const currentBridge = attachPluginPageBridge(element, {
      pluginId: props.pluginId,
      sessionId: props.sessionId,
      theme: currentHostTheme(),
      signal: lifetime.signal,
    });
    bridge = currentBridge;

    const root = document.querySelector<HTMLElement>(".mweb-application") ??
      document.documentElement;
    themeObserver = new MutationObserver(() => {
      currentBridge.updateState({ theme: currentHostTheme() });
    });
    themeObserver.observe(root, { attributes: true, attributeFilter: ["data-theme"] });
  },
  { flush: "post" },
);

watch(
  () => props.workspaceRoot,
  (next, previous) => {
    if (next !== previous) teardown("workspace_changed", true);
  },
);

watch(
  () => props.sessionId,
  (sessionId, previous) => {
    if (sessionId !== previous) {
      // Session switches without an identical confirmed workspace root must not reuse a bridge.
      if (!props.workspaceRoot) teardown("session_changed", true);
      else bridge?.updateState({ sessionId });
    }
  },
);

if (props.fetchLease) {
  void watchPageLease(
    props.fetchLease,
    props.pluginId,
    props.sessionId,
    props.workspaceRoot,
    lifetime.signal,
  );
}

onScopeDispose(() => teardown("plugin_page_unmounted", false));
</script>

<template>
  <div class="mweb-plugin-page-host">
    <header class="mweb-plugin-page-header">
      <strong>{{ name }}</strong>
      <button
        type="button"
        class="mweb-ghost"
        @click="teardown('plugin_page_closed', true)"
      >{{ closeLabel }}</button>
    </header>
    <iframe
      ref="frame"
      class="mweb-plugin-page-frame"
      :title="name"
      :src="url"
      sandbox="allow-scripts"
      referrerpolicy="no-referrer"
    />
  </div>
</template>

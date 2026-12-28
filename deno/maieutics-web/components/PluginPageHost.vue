<script setup lang="ts">
import { onScopeDispose, ref, watch } from "vue";
import {
  attachPluginPageBridge,
  type PluginPageBridgeHandle,
  type PluginPageTheme,
} from "../../maieutics-output-client/pluginPageBridge.ts";
import { type ConfirmedPluginPageLease, watchPluginPageLease } from "../pluginPageLease.ts";

const props = defineProps<{
  pluginId: string;
  name: string;
  url: string;
  sessionId: string;
  workspaceRoot?: string;
  expectedFingerprint?: string;
  leaseTimeoutMs?: number;
  closeLabel: string;
  fetchLease?: (path: string, signal: AbortSignal) => Promise<Response>;
  onClose: (reason: string) => void;
}>();

const frame = ref<HTMLIFrameElement>();
const confirmedLease = ref<ConfirmedPluginPageLease>();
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
  confirmedLease.value = undefined;
  themeObserver?.disconnect();
  themeObserver = undefined;
  bridge?.revoke(reason);
  bridge = undefined;
  if (!lifetime.signal.aborted) lifetime.abort(reason);
  if (notifyParent) props.onClose(reason);
};

watch(
  frame,
  (element) => {
    themeObserver?.disconnect();
    themeObserver = undefined;
    bridge?.dispose();
    bridge = undefined;
    if (!element || !confirmedLease.value || closed) return;

    const currentBridge = attachPluginPageBridge(element, {
      pluginId: confirmedLease.value.pluginId,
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
  void watchPluginPageLease({
    fetchLease: props.fetchLease,
    pluginId: props.pluginId,
    sessionId: props.sessionId,
    workspaceRoot: props.workspaceRoot,
    fallbackUrl: props.url,
    expectedFingerprint: props.expectedFingerprint,
    timeoutMs: props.leaseTimeoutMs,
    signal: lifetime.signal,
    onActive: (lease) => {
      if (!closed) confirmedLease.value = lease;
    },
    onRevoked: (reason) => teardown(reason, true),
  });
} else {
  teardown("plugin_lease_unavailable", true);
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
      v-if="confirmedLease"
      ref="frame"
      class="mweb-plugin-page-frame"
      :title="name"
      :src="confirmedLease.pageUrl"
      sandbox="allow-scripts"
      referrerpolicy="no-referrer"
    />
  </div>
</template>

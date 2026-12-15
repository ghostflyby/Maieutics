<script setup lang="ts">
import { computed, onMounted, onScopeDispose, ref, shallowRef } from "vue";
import type {
  PluginInfo,
  PluginSlot,
  PluginViews,
} from "../../maieutics-frontend/frontendProtocol.ts";
import { pluginApprovalActive } from "../../maieutics-frontend/pluginPage.ts";
import type { ConversationLocalizer } from "../localization.ts";
import messages from "../locales/en.json" with { type: "json" };

const props = defineProps<
  { host: PluginViews; localize: ConversationLocalizer; signal: AbortSignal }
>();
type Selection = { plugin: PluginInfo; slot: PluginSlot; owner: AbortController; viewId?: string };
const catalog = shallowRef<PluginInfo[]>([]);
const current = shallowRef<Selection>();
const fields = ref<Record<string, string | number | boolean>>({});
const submitting = ref(false);
const notice = ref("");
const result = ref("");
const owner = new AbortController();
const lifetime = AbortSignal.any([owner.signal, props.signal]);
const regions = shallowRef<Partial<Record<PluginSlot, HTMLElement>>>({});
function bindRegions() {
  regions.value = {
    sidebarView: document.getElementById("plugin-sidebar") ?? undefined,
    inspectorTab: document.getElementById("plugin-inspector") ?? undefined,
    toolbarAction: document.getElementById("plugin-toolbar") ?? undefined,
  };
}
const panel = computed(() => {
  const slot = current.value?.slot;
  return slot === "sidebarView" || slot === "inspectorTab" ? regions.value[slot] : document.body;
});
const entries = computed(() =>
  catalog.value.flatMap((plugin) => {
    const slots = plugin.slots?.length
      ? plugin.slots
      : plugin.hasSubmitTool
      ? ["composerAction" as const]
      : [];
    return slots.map((slot) => ({ slot, plugin }));
  })
);
const external = computed(() => entries.value.filter((item) => item.slot !== "composerAction"));
const composer = computed(() => entries.value.filter((item) => item.slot === "composerAction"));
const failed = () => {
  if (!lifetime.aborted) notice.value = props.localize(messages.pluginViewError);
};
function show(id: string) {
  const entry = entries.value.find((item) => item.plugin.id === id);
  if (entry) void select(entry.plugin, entry.slot);
}
async function load() {
  try {
    const response = await props.host.list(lifetime);
    if (!lifetime.aborted) {
      catalog.value = (response.plugins ?? []).filter((item) =>
        pluginApprovalActive(item.approvalState) &&
        !item.formError && (item.form?.fields?.length || item.hasSubmitTool || item.pageUrl)
      );
    }
    if (lifetime.aborted) return;
    if (current.value && !catalog.value.some((item) => item.id === current.value?.plugin.id)) {
      close("unmount");
    }
    if (response.selected) show(response.selected);
  } catch {
    if (catalog.value.length) failed();
  }
}
async function release(selection: Selection, action: "unmount" | "cancel") {
  const viewId = selection.viewId;
  if (!viewId) return;
  selection.viewId = undefined;
  try {
    await props.host.change(selection.plugin.id, { action, viewId }, AbortSignal.timeout(5000));
  } catch {
    if (!selection.owner.signal.aborted) failed();
  }
}
function close(action: "unmount" | "cancel" = "cancel") {
  const previous = current.value;
  current.value = undefined;
  fields.value = {};
  submitting.value = false;
  result.value = "";
  notice.value = "";
  if (previous) {
    previous.owner.abort();
    void release(previous, action);
  }
}
async function select(plugin: PluginInfo, slot: PluginSlot) {
  close("unmount");
  if (lifetime.aborted) return;
  const selection: Selection = { plugin, slot, owner: new AbortController() };
  current.value = selection;
  if (!plugin.form || (!plugin.hasSubmitTool && plugin.pageUrl)) {
    try {
      await props.host.open(plugin.id, selection.owner.signal);
    } catch {
      if (current.value === selection) failed();
    }
    return;
  }
  try {
    const answer = await props.host.change(
      plugin.id,
      { action: "mount" },
      AbortSignal.timeout(10000),
    );
    if (current.value !== selection) {
      selection.viewId = answer.viewId;
      await release(selection, "unmount");
      return;
    }
    fields.value = Object.fromEntries(
      plugin.form.fields.filter((field) => field.type === "boolean").map(
        (field) => [field.name, false],
      ),
    );
    current.value = { ...selection, viewId: answer.viewId };
  } catch {
    if (current.value === selection) failed();
  }
}
async function submit() {
  const selection = current.value;
  if (!selection?.viewId || submitting.value || !selection.plugin.hasSubmitTool) return;
  submitting.value = true;
  notice.value = "";
  const { viewId, plugin } = selection;
  const change = props.host.change;
  const signal = selection.owner.signal;
  try {
    const values = Object.fromEntries(
      Object.entries(fields.value).filter(([, value]) => value !== ""),
    );
    await change(plugin.id, { action: "update", viewId, values }, signal);
    signal.throwIfAborted();
    const response = await change(plugin.id, { action: "submit", viewId }, signal);
    if (selection !== current.value) return;
    result.value = JSON.stringify(response.result ?? null, null, 2);
    current.value = { ...selection, viewId: undefined };
    fields.value = {};
  } catch {
    if (selection === current.value) failed();
  } finally {
    if (!signal.aborted) submitting.value = false;
  }
}
onMounted(() => {
  bindRegions();
  const shell = document.querySelector(".mweb-shell");
  if (shell) {
    const observer = new MutationObserver(() => {
      bindRegions();
      if (current.value?.slot === "inspectorTab" && !regions.value.inspectorTab) close("unmount");
    });
    observer.observe(shell, { childList: true });
    lifetime.addEventListener("abort", () => observer.disconnect(), { once: true });
  }
  void load().then(() => {
    if (!lifetime.aborted) props.host.observe?.(show, lifetime);
  });
  globalThis.addEventListener("focus", load, { signal: lifetime });
  lifetime.addEventListener("abort", () => close("unmount"), { once: true });
});
onScopeDispose(() => owner.abort());
</script>

<template>
  <template v-for="{plugin,slot} in external" :key="plugin.id+slot">
    <Teleport v-if="regions[slot]" :to="regions[slot]">
      <button type="button" class="mui-plugin-action" :data-plugin-slot="slot"
        :role="slot==='inspectorTab' ? 'tab' : undefined"
        :aria-selected="slot==='inspectorTab' ? current?.slot===slot && current.plugin.id===plugin.id : undefined"
        :aria-expanded="current?.slot===slot && current.plugin.id===plugin.id"
        @click="select(plugin,slot)">
        {{ plugin.name }} · {{ localize(messages[slot]) }}
      </button>
    </Teleport>
  </template>
  <button v-for="{plugin,slot} in composer" :key="plugin.id" type="button"
    :data-plugin-slot="slot" class="mui-plugin-action"
    @click="select(plugin,slot)">{{ plugin.name }}</button>
  <Teleport v-if="panel" :to="panel">
    <aside v-if="current" class="mui-plugin-view" :data-slot="current.slot"
      :aria-label="current.plugin.name" @keydown.esc="close()">
      <header>
        <strong>{{ current.plugin.form?.title ?? current.plugin.name }}</strong>
        <button type="button"
          @click="close()">{{ current.plugin.form?.cancelLabel ?? localize(messages.closePlugin) }}</button>
      </header>
      <button v-if="current.plugin.pageUrl" type="button"
        @click="host.open(current.plugin.id,current.owner.signal).catch(failed)">{{ localize(messages.pluginPage) }}</button>
      <form v-if="current.viewId && current.plugin.form" @submit.prevent="submit">
        <fieldset :disabled="submitting">
          <label v-for="field in current.plugin.form.fields" :key="field.name">
            {{ field.label ?? field.name }}
            <select v-if="field.type==='choice'" v-model="fields[field.name]" :required="field.required">
              <option v-for="choice in field.choices" :key="choice.value" :value="choice.value">{{ choice.label }}</option>
            </select>
            <textarea v-else-if="field.type==='textarea'" v-model="fields[field.name]" :required="field.required" />
            <input v-else-if="field.type==='boolean'" type="checkbox" v-model="fields[field.name]" />
            <input v-else :type="field.type==='number'?'number':field.type==='password'?'password':'text'"
              v-model="fields[field.name]" step="any" :placeholder="field.placeholder" :required="field.required" />
          </label>
          <button v-if="current.plugin.hasSubmitTool"
            type="submit">{{ current.plugin.form.submitLabel ?? localize(messages.submitPlugin) }}</button>
        </fieldset>
      </form>
      <p v-if="notice" role="alert">{{ notice }}</p>
      <pre v-if="result" role="status">{{ result }}</pre>
    </aside>
  </Teleport>
</template>

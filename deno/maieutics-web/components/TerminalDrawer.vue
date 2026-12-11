<script setup lang="ts">
import { computed, ref } from "vue";
import { defaultLocalizer, formatMessage, type Localizer } from "../localize.ts";
import type { TerminalPlaneModel } from "../contracts.ts";

const props = defineProps<{
  localize?: Localizer;
  model: TerminalPlaneModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);
const input = ref("");
const closed = computed(() => props.model.terminal?.frame?.type === "terminal.closed");

const screen = computed(() => {
  const frame = props.model.terminal?.frame;
  if (!frame) return "";
  const rows = [...frame.lines].sort((left, right) => left.row - right.row);
  const count = Math.max(frame.rows, (rows.at(-1)?.row ?? -1) + 1);
  const lines = new Array<string>(count).fill("");
  for (const row of rows) {
    if (row.row >= 0 && row.row < count) lines[row.row] = row.text;
  }
  return lines.join("\n").replace(/\s+$/u, "");
});

const send = () => {
  if (closed.value || !input.value || props.model.disabled) return;
  const text = input.value;
  input.value = "";
  props.model.onInput(`${text}\n`);
};
</script>

<template>
  <section class="mweb-terminal" :aria-label="t('terminalViewer')">
    <header class="mweb-terminal-header">
      <h2>{{ t("terminals") }}</h2>
      <button
        type="button"
        class="mweb-ghost"
        :disabled="model.disabled"
        @click="model.onRefresh"
      >{{ t("refreshTerminals") }}</button>
    </header>
    <p v-if="!model.terminals.length" class="mweb-muted">{{ t("noTerminals") }}</p>
    <ul v-else class="mweb-terminal-list">
      <li v-for="terminal in model.terminals" :key="terminal.sessionId">
        <button
          type="button"
          class="mweb-terminal-item"
          :data-active="terminal.sessionId === model.selectedId ? 'true' : undefined"
          @click="model.onOpen(terminal.sessionId)"
        >
          <span>{{ terminal.kind }} {{ terminal.sessionId.slice(-8) }}</span>
          <span class="mweb-muted">
            {{ terminal.state }}{{ terminal.exitCode === undefined ? "" : ` · exit ${terminal.exitCode}` }}
          </span>
        </button>
      </li>
    </ul>
    <template v-if="model.terminal">
      <p v-if="model.terminal.error" class="mweb-detail-note" role="alert">
        {{ formatMessage(t, model.terminal.error) }}
      </p>
      <button
        v-if="model.onLoadScrollback && !closed"
        type="button"
        class="mweb-ghost"
        :disabled="model.disabled"
        @click="model.onLoadScrollback"
      >{{ t("loadTerminalScrollback") }}</button>
      <pre
        v-if="model.terminal.scrollback?.length"
        class="mweb-terminal-screen"
        :aria-label="t('terminalScrollback')"
      >{{ model.terminal.scrollback.join("\n") }}</pre>
      <p v-else-if="model.terminal.scrollback"
        class="mweb-muted">{{ t("noTerminalScrollback") }}</p>
      <pre class="mweb-terminal-screen" :aria-label="t('terminalScreen')">{{ screen }}</pre>
      <p v-if="closed" class="mweb-muted" role="status">
        {{ model.terminal.frame?.exitCode == null
          ? t("terminalEnded")
          : t("terminalExited", model.terminal.frame.exitCode) }}
      </p>
      <form class="mweb-terminal-input" @submit.prevent="send">
        <input
          v-if="!closed"
          v-model="input"
          type="text"
          :placeholder="t('terminalInputPlaceholder')"
          :disabled="model.disabled || model.terminal.busy"
          :aria-label="t('terminalInput')"
          autocomplete="off"
          spellcheck="false"
        >
        <button v-if="!closed" type="submit"
          :disabled="model.disabled || !input">{{ t("sendTerminalInput") }}</button>
        <button
          type="button"
          v-if="!closed"
          class="mweb-stop"
          :disabled="model.disabled"
          @click="model.onInterrupt"
        >{{ t("interruptTerminal") }}</button>
        <button
          v-if="model.onEnd && model.selectedId && !closed"
          type="button"
          class="mweb-stop"
          :disabled="model.disabled"
          @click="model.onEnd?.(model.terminal.id)"
        >{{ t("endTerminal") }}</button>
        <button type="button" class="mweb-ghost" @click="model.onClose">
          {{ t("closeTerminal") }}
        </button>
      </form>
    </template>
  </section>
</template>

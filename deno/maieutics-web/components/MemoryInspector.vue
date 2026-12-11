<script setup lang="ts">
import { onMounted, onScopeDispose, ref, shallowRef } from "vue";
import { memoryClient, type MemoryNote } from "../../maieutics-frontend/frontendMemory.ts";
import type { BrowserMemoryInspectorModel } from "../appModel.ts";
import { type BrowserMessage, formatMessage, type Localizer } from "../localize.ts";
import { safeError } from "../session.ts";

const props = defineProps<{
  localize: Localizer;
  model: BrowserMemoryInspectorModel;
}>();

const t = props.localize;
const owner = new AbortController();
onScopeDispose(() => owner.abort());
const api = memoryClient(props.model.request, props.model.sessionId, owner.signal);
const notes = shallowRef<MemoryNote[]>();
const editing = shallowRef<MemoryNote>();
const text = ref("");
const scope = ref<MemoryNote["scope"]>("project");
const busy = ref(false);
const error = shallowRef<BrowserMessage>();

async function run(work: () => Promise<void>) {
  if (busy.value || owner.signal.aborted) return;
  busy.value = true;
  error.value = undefined;
  try {
    await work();
  } catch (failure) {
    if (!owner.signal.aborted) error.value = safeError(failure);
  } finally {
    busy.value = false;
  }
}

async function readNotes() {
  notes.value = (await api.list()).notes;
}

function refresh() {
  void run(readNotes);
}

function edit(note: MemoryNote) {
  editing.value = note;
  scope.value = note.scope;
  text.value = note.text;
}

function resetEditor() {
  editing.value = undefined;
  text.value = "";
}

function save() {
  const updated = text.value.trim();
  if (updated.length === 0) return;
  const target = editing.value;
  void run(async () => {
    await api.write({ scope: target?.scope ?? scope.value, id: target?.id, text: updated });
    resetEditor();
    await readNotes();
  });
}

function remove(note: MemoryNote) {
  if (!confirm(t("confirmDeleteMemory"))) return;
  void run(async () => {
    await api.remove(note);
    if (editing.value?.id === note.id && editing.value.scope === note.scope) resetEditor();
    await readNotes();
  });
}

onMounted(refresh);
</script>

<template>
  <section class="mweb-memory-inspector" :aria-label="t('memory')">
    <button type="button" class="mweb-ghost" :disabled="busy"
      @click="refresh">{{ t("refresh") }}</button>
    <p v-if="error" role="alert">{{ formatMessage(t, error) }}</p>
    <p v-if="!notes && busy" class="mweb-muted" role="status">{{ t("loading") }}</p>
    <p v-else-if="notes?.length === 0" class="mweb-muted">{{ t("none") }}</p>
    <ul v-if="notes?.length" class="mweb-memory-list">
      <li v-for="note in notes" :key="`${note.scope}-${note.id}`">
        <span
          class="mweb-muted">{{ t(note.scope === "project" ? "memoryProject" : "memoryUser") }}</span>
        <p>{{ note.text }}</p>
        <button type="button" class="mweb-ghost" :disabled="busy"
          @click="edit(note)">{{ t("memoryEdit") }}</button>
        <button type="button" class="mweb-ghost" :disabled="busy"
          @click="remove(note)">{{ t("memoryDelete") }}</button>
      </li>
    </ul>
    <form @submit.prevent="save">
      <label>
        {{ t("memoryScope") }}
        <select v-model="scope" :disabled="busy || !!editing">
          <option value="project">{{ t("memoryProject") }}</option>
          <option value="user">{{ t("memoryUser") }}</option>
        </select>
      </label>
      <textarea
        v-model="text"
        maxlength="4000"
        :aria-label="t('memoryPlaceholder')"
        :placeholder="t('memoryPlaceholder')"
        :disabled="busy"
      />
      <button type="submit" class="mweb-primary" :disabled="busy || text.trim().length === 0">
        {{ t(editing ? "memorySave" : "memoryAdd") }}
      </button>
      <button v-if="editing" type="button" class="mweb-ghost" :disabled="busy" @click="resetEditor">
        {{ t("memoryCancelEdit") }}
      </button>
    </form>
  </section>
</template>

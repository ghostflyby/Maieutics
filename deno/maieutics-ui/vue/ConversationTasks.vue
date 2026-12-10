<script setup lang="ts">
import { computed } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import { isSettled, shortTaskId, taskDetailText, taskStatusLabel } from "../core/taskPlane.ts";
import type { TaskPlaneModel } from "./contracts.ts";

const props = defineProps<{
  model: TaskPlaneModel;
  localize?: ConversationLocalizer;
}>();

const t: ConversationLocalizer = (message, ...args) =>
  (props.localize ?? formatConversationMessage)(message, ...args);

const entries = computed(() => props.model.entries);
</script>

<template>
  <section class="mui-tasks" :aria-label="t(messages.taskActivity)">
    <header class="mui-tasks-header">
      <h2>{{ t(messages.tasks) }}</h2>
      <button
        type="button"
        class="mui-tasks-action"
        :disabled="model.busy || model.disabled"
        @click="model.onRefresh"
      >{{ t(messages.refreshTasks) }}</button>
    </header>
    <p v-if="model.error" class="mui-tasks-notice" role="alert">{{ model.error }}</p>
    <p v-else-if="!entries.length" class="mui-tasks-notice">
      {{ model.busy ? t(messages.tasksLoading) : t(messages.emptyTasks) }}
    </p>
    <ul v-else class="mui-tasks-list">
      <li
        v-for="task in entries"
        :key="task.uri"
        :data-active="task.uri === model.selectedUri ? 'true' : undefined"
      >
        <button
          type="button"
          class="mui-task-row"
          :disabled="model.disabled"
          @click="model.onSelect(task)"
        >
          <span class="mui-task-kind">{{ task.kind }} {{ shortTaskId(task) }}</span>
          <span class="mui-task-status">{{ taskStatusLabel(task) }}</span>
        </button>
        <button
          v-if="!isSettled(task.status)"
          type="button"
          class="mui-tasks-action"
          :disabled="model.busy || model.disabled"
          @click="model.onCancel(task)"
        >{{ t(messages.cancelTask) }}</button>
      </li>
    </ul>
    <article v-if="model.detail" class="mui-task-detail">
      <header class="mui-tasks-header">
        <h3>{{ t(messages.taskDetail) }}</h3>
        <button type="button" class="mui-tasks-action" @click="model.onCloseDetail">
          {{ t(messages.closeTaskDetail) }}
        </button>
      </header>
      <pre>{{ taskDetailText(model.detail) }}</pre>
    </article>
  </section>
</template>

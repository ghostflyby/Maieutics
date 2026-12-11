<script setup lang="ts">
import { computed, ref } from "vue";
import type { PlanState } from "../../maieutics-frontend/frontendProtocol.ts";
import messages from "../locales/en.json" with { type: "json" };
import { type ConversationLocalizer, formatConversationMessage } from "../localization.ts";
import UiIcon from "./UiIcon.vue";

const props = defineProps<{
  plan?: PlanState;
  localize?: ConversationLocalizer;
}>();

const localize: ConversationLocalizer = (message, ...args) =>
  (props.localize ?? formatConversationMessage)(message, ...args);

const open = ref(false);
const total = computed(() => props.plan?.steps.length ?? 0);
const completed = computed(
  () => props.plan?.steps.filter((step) => step.status === "completed").length ?? 0,
);
const current = computed(
  () => props.plan?.steps.find((step) => step.status === "in_progress")?.step,
);
</script>

<template>
  <div v-if="plan && total > 0" class="mui-plan" :data-revision="plan.revision">
    <button
      type="button"
      class="mui-button mui-plan-summary"
      :aria-expanded="open"
      :title="plan.explanation"
      @click="open = !open"
    >
      <UiIcon name="checklist" :size="13" />
      <span class="mui-plan-count">{{ localize(messages.planProgress, completed, total) }}</span>
      <span v-if="current" class="mui-plan-current">{{ current }}</span>
      <UiIcon :name="open ? 'chevronDown' : 'chevronRight'" :size="12" />
    </button>
    <ol v-if="open" class="mui-plan-steps" :aria-label="localize(messages.planSteps)">
      <li v-for="(step, index) in plan.steps" :key="index" :data-status="step.status">
        <span class="mui-plan-mark"
          aria-hidden="true">{{ step.status === "completed" ? "✓" : step.status === "in_progress" ? "▶" : "○" }}</span>
        <span>{{ step.step }}</span>
      </li>
    </ol>
  </div>
</template>

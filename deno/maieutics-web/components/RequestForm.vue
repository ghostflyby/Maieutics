<script setup lang="ts">
import { computed, reactive, ref, watch } from "vue";
import { defaultLocalizer, formatMessage, type Localizer } from "../localize.ts";
import type { RequestModel } from "../contracts.ts";

function asRecord(value: unknown): Record<string, unknown> {
  return value && typeof value === "object" && !Array.isArray(value)
    ? value as Record<string, unknown>
    : {};
}

const props = defineProps<{
  localize?: Localizer;
  model: RequestModel;
}>();

const t: Localizer = (key, ...args) => (props.localize ?? defaultLocalizer)(key, ...args);

const values = reactive(new Map<string, string | boolean>());
const localError = ref("");

watch(() => props.model.request.requestId, () => {
  values.clear();
  localError.value = "";
});

const schema = computed(() => asRecord(props.model.request.schema));
const properties = computed(() => asRecord(schema.value.properties));
const fields = computed(() => Object.entries(properties.value));
const approval = computed(() => props.model.request.kind === "approval");
const structured = computed(() =>
  props.model.request.kind === "request" || props.model.request.kind === "elicitation"
);
const tooLarge = computed(() =>
  fields.value.length > 64 || String(schema.value.description ?? "").length > 64_000
);

const parsedFields = computed(() =>
  fields.value.map(([name, field]) => {
    const rule = asRecord(field);
    const choices = Array.isArray(rule.enum) ? rule.enum.slice(0, 64).map(String) : undefined;
    const type = typeof rule.type === "string" ? rule.type : undefined;
    return {
      name,
      rule,
      choices,
      type,
      title: String(rule.title ?? name),
      description: rule.description ? String(rule.description) : undefined,
    };
  })
);

const submit = (action: string) => {
  localError.value = "";
  const request = props.model.request;
  try {
    let result: unknown = "";
    if (structured.value) {
      result = Object.fromEntries(
        fields.value.filter(([name, field]) =>
          values.has(name) || asRecord(field).default !== undefined ||
          asRecord(field).type === "boolean"
        ).map(([name, field]) => {
          const rule = asRecord(field);
          const value = values.get(name) ?? rule.default ??
            (rule.type === "boolean" ? false : undefined);
          if (rule.type === "number" || rule.type === "integer") {
            const number = Number(value);
            if (
              !Number.isFinite(number) ||
              (rule.type === "integer" && !Number.isInteger(number))
            ) throw new Error(t("invalidNumber", name));
            return [name, number];
          }
          if (rule.type === "object" || rule.type === "array") {
            return [name, JSON.parse(String(value))];
          }
          return [name, value];
        }),
      );
    } else if (!approval.value) {
      result = values.get("input") ?? "";
    }
    if (action === "accept" && structured.value && Array.isArray(schema.value.required)) {
      for (const name of schema.value.required) {
        if (!(name in asRecord(result))) throw new Error(t("requiredField", String(name)));
      }
    }
    props.model.onAnswer(action, structured.value ? JSON.stringify(result) : String(result));
  } catch (error) {
    localError.value = error instanceof Error ? error.message : t("checkInput");
  }
};

const onSubmit = () => {
  if (!props.model.busy && !tooLarge.value) submit("accept");
};
</script>

<template>
  <form class="mweb-request" :aria-label="t('answerRequest')" @submit.prevent="onSubmit">
    <h2>{{ approval ? t("approvalNeeded") : t("answerNeeded") }}</h2>
    <p class="mweb-request-prompt">{{ model.request.prompt ?? t("enterValue") }}</p>
    <p v-if="model.request.tool"
      class="mweb-request-tool">{{ t("toolName", model.request.tool) }}</p>
    <pre v-if="schema.description">{{ String(schema.description) }}</pre>
    <p v-if="tooLarge" role="alert" class="mweb-error">{{ t("requestDisplayLimit") }}</p>
    <template v-if="!approval && !tooLarge">
      <template v-if="structured">
        <label v-for="field in parsedFields" :key="field.name">
          <span>{{ field.title }}</span>
          <input
            v-if="field.type === 'boolean'"
            type="checkbox"
            :disabled="model.busy"
            :checked="(values.get(field.name) ?? field.rule.default) === true"
            @change="values.set(field.name, ($event.target as HTMLInputElement).checked)"
          >
          <select
            v-else-if="field.choices"
            :disabled="model.busy"
            :value="String(values.get(field.name) ?? field.rule.default ?? '')"
            @change="values.set(field.name, ($event.target as HTMLSelectElement).value)"
          >
            <option value="" disabled>{{ t("chooseOption") }}</option>
            <option v-for="choice in field.choices" :key="choice"
              :value="choice">{{ choice }}</option>
          </select>
          <input
            v-else
            :type="field.type === 'number' || field.type === 'integer' ? 'number' : 'text'"
            :step="field.type === 'integer' ? '1' : 'any'"
            :disabled="model.busy"
            :value="String(values.get(field.name) ?? field.rule.default ?? '')"
            maxlength="64000"
            @input="values.set(field.name, ($event.target as HTMLInputElement).value)"
            @change="values.set(field.name, ($event.target as HTMLInputElement).value)"
          >
          <small v-if="field.description">{{ field.description }}</small>
        </label>
      </template>
      <label v-else>
        <span>{{ t("input") }}</span>
        <input
          :type="model.request.password ? 'password' : 'text'"
          autocomplete="off"
          maxlength="64000"
          :disabled="model.busy"
          :value="String(values.get('input') ?? '')"
          @input="values.set('input', ($event.target as HTMLInputElement).value)"
        >
      </label>
    </template>
    <p v-if="localError || model.error" role="alert" class="mweb-error">
      {{ localError || formatMessage(t, model.error ?? "") }}
    </p>
    <footer class="mweb-request-actions">
      <button
        type="submit"
        class="mweb-primary"
        :disabled="model.busy || tooLarge"
      >{{ approval ? t("allowOnce") : t("submitAnswer") }}</button>
      <button
        v-if="approval && model.request.allowAlways !== false"
        type="button"
        :disabled="model.busy || tooLarge"
        @click="submit('always')"
      >{{ t("allowForSession") }}</button>
      <button
        type="button"
        class="mweb-ghost"
        :disabled="model.busy"
        @click="model.onAnswer('decline', '')"
      >{{ approval ? t("denyRequest") : t("declineRequest") }}</button>
    </footer>
  </form>
</template>

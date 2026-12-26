<script setup lang="ts">
import { computed } from "vue";
import messages from "../locales/en.json" with { type: "json" };
import {
  encodeEnumValue,
  formatSchemaValue,
  newPluginSettingItem,
  schemaDescription,
  schemaEnum,
  schemaProperties,
  schemaRequired,
  schemaTitle,
  schemaType,
  schemaWriteOnly,
} from "../core/pluginSettings.ts";
import { type ConversationLocalizer } from "../localization.ts";

const props = withDefaults(
  defineProps<{
    name: string;
    schema: Record<string, unknown>;
    modelValue: unknown;
    required?: boolean;
    secret?: boolean;
    path?: string;
    localize: ConversationLocalizer;
  }>(),
  {
    required: false,
    secret: false,
    path: "",
  },
);

const emit = defineEmits<{
  "update:modelValue": [value: unknown];
}>();

const type = computed(() => schemaType(props.schema));
const title = computed(() => schemaTitle(props.schema, props.name));
const description = computed(() => schemaDescription(props.schema));
const enumValues = computed(() => schemaEnum(props.schema));
const properties = computed(() => schemaProperties(props.schema));
const isSecret = computed(() => props.secret || schemaWriteOnly(props.schema));
const itemSchema = computed(() => {
  const items = props.schema.items;
  return items && typeof items === "object" && !Array.isArray(items)
    ? items as Record<string, unknown>
    : undefined;
});
const isArray = computed(() => type.value === "array");
const isObject = computed(() => type.value === "object");
const object = computed<Record<string, unknown>>(() =>
  props.modelValue && typeof props.modelValue === "object" && !Array.isArray(props.modelValue)
    ? props.modelValue as Record<string, unknown>
    : {}
);
const items = computed<readonly unknown[]>(() =>
  Array.isArray(props.modelValue) ? props.modelValue : []
);
const inputValue = computed(() => formatSchemaValue(props.schema, props.modelValue));
const objectJson = computed(() => {
  if (typeof props.modelValue === "string") return props.modelValue;
  if (props.modelValue === undefined || props.modelValue === null) {
    return isSecret.value ? "" : "{}";
  }
  return JSON.stringify(props.modelValue, null, 2);
});
const inputType = computed(() =>
  type.value === "integer" || type.value === "number" ? "number" : "text"
);
const minValue = computed(() =>
  typeof props.schema.minimum === "number" ? String(props.schema.minimum) : undefined
);
const maxValue = computed(() =>
  typeof props.schema.maximum === "number" ? String(props.schema.maximum) : undefined
);
const maxLength = computed(() =>
  type.value === "string" && typeof props.schema.maxLength === "number"
    ? props.schema.maxLength
    : undefined
);
const update = (value: unknown) => emit("update:modelValue", value);
const updateObjectJson = (event: Event) => {
  if (event.target instanceof HTMLTextAreaElement) update(event.target.value);
};
const updateInput = (event: Event) => {
  if (event.target instanceof HTMLInputElement || event.target instanceof HTMLTextAreaElement) {
    update(event.target.value);
  }
};
const updateBoolean = (event: Event) => {
  if (event.target instanceof HTMLInputElement) update(event.target.checked);
};
const updateSelect = (event: Event) => {
  if (event.target instanceof HTMLSelectElement) update(event.target.value);
};
const childValue = (name: string) => object.value[name];
const setChild = (name: string, value: unknown) => {
  update({ ...object.value, [name]: value });
};
const setItem = (index: number, value: unknown) => {
  const next = [...items.value];
  next[index] = value;
  update(next);
};
const addItem = () =>
  update([...items.value, itemSchema.value ? newPluginSettingItem(itemSchema.value) : ""]);
const removeItem = (index: number) =>
  update(items.value.filter((_, position) => position !== index));
const formatEnumLabel = (value: unknown) => {
  if (typeof value === "string") return value;
  if (value === null) return "null";
  return JSON.stringify(value);
};
const childPath = (name: string) => props.path ? `${props.path}.${name}` : name;
</script>

<template>
  <fieldset v-if="isObject && properties.length" class="mui-settings-object">
    <legend class="mui-settings-label">
      {{ title }}<span v-if="required"> *</span>
    </legend>
    <small v-if="description" class="mui-settings-description">{{ description }}</small>
    <PluginSettingsField
      v-for="[childName, childSchema] in properties"
      :key="childName"
      :name="childName"
      :schema="childSchema"
      :model-value="childValue(childName)"
      :required="schemaRequired(props.schema, childName)"
      :secret="isSecret"
      :path="childPath(childName)"
      :localize="localize"
      @update:model-value="setChild(childName, $event)"
    />
  </fieldset>
  <fieldset v-else-if="isArray" class="mui-settings-array">
    <legend class="mui-settings-label">
      {{ title }}<span v-if="required"> *</span>
    </legend>
    <small v-if="description" class="mui-settings-description">{{ description }}</small>
    <ul v-if="items.length" class="mui-settings-items">
      <li v-for="(item, index) in items" :key="index">
        <PluginSettingsField
          v-if="itemSchema"
          :name="`${title} ${index + 1}`"
          :schema="itemSchema"
          :model-value="item"
          :secret="isSecret"
          :path="`${path || name}[${index}]`"
          :localize="localize"
          @update:model-value="setItem(index, $event)"
        />
        <input
          v-else
          class="mui-settings-input"
          :type="isSecret ? 'password' : 'text'"
          :autocomplete="isSecret ? 'new-password' : undefined"
          :value="String(item ?? '')"
          :placeholder="isSecret ? localize(messages.pluginSettingSecretPlaceholder) : undefined"
          @input="setItem(index, ($event.target as HTMLInputElement).value)"
        >
        <button
          type="button"
          class="mui-button mui-settings-remove"
          @click="removeItem(index)"
        >{{ localize(messages.pluginSettingRemoveItem) }}</button>
      </li>
    </ul>
    <button type="button" class="mui-button" @click="addItem">
      {{ localize(messages.pluginSettingAddItem) }}
    </button>
    <button
      v-if="isSecret && isArray && modelValue === undefined"
      type="button"
      class="mui-button"
      @click="update([])"
    >{{ localize(messages.pluginSettingClearSecret) }}</button>
  </fieldset>
  <label v-else class="mui-settings-field">
    <span class="mui-settings-label">
      {{ title }}<span v-if="required"> *</span>
    </span>
    <small v-if="description" class="mui-settings-description">{{ description }}</small>
    <select
      v-if="enumValues.length && !isSecret"
      class="mui-settings-input"
      :value="typeof modelValue === 'string' ? modelValue : encodeEnumValue(modelValue)"
      @change="updateSelect"
    >
      <option
        v-for="candidate in enumValues"
        :key="encodeEnumValue(candidate)"
        :value="encodeEnumValue(candidate)"
      >{{ formatEnumLabel(candidate) }}</option>
    </select>
    <input
      v-else-if="type === 'boolean' && !isSecret"
      class="mui-settings-checkbox"
      type="checkbox"
      :checked="modelValue === true"
      @change="updateBoolean"
    >
    <template v-else-if="type === 'object'">
      <textarea
        class="mui-settings-input mui-settings-json"
        :class="{ 'mui-settings-secret': isSecret }"
        :value="objectJson"
        :placeholder="isSecret ? localize(messages.pluginSettingSecretPlaceholder) : ''"
        autocomplete="off"
        spellcheck="false"
        @input="updateObjectJson"
      />
    </template>
    <input
      v-else-if="isSecret"
      class="mui-settings-input"
      type="password"
      autocomplete="new-password"
      :value="typeof modelValue === 'string' || typeof modelValue === 'boolean'
        ? String(modelValue)
        : ''"
      :placeholder="localize(messages.pluginSettingSecretPlaceholder)"
      @input="updateInput"
    >
    <input
      v-else
      class="mui-settings-input"
      :type="inputType"
      :value="inputValue"
      :min="minValue"
      :max="maxValue"
      :maxlength="maxLength"
      :step="type === 'integer' ? 1 : 'any'"
      @input="updateInput"
    >
  </label>
</template>

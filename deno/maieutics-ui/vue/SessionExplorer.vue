<script setup lang="ts">
import { computed, reactive } from "vue";
import type { SessionExplorerGroup, SessionExplorerItem } from "./contracts.ts";
import UiButton from "./UiButton.vue";
import UiIcon from "./UiIcon.vue";

const props = withDefaults(
  defineProps<{
    ariaLabel: string;
    groups: readonly SessionExplorerGroup[];
    createLabel?: string;
    createClass?: string;
    createBusy?: boolean;
    searchable?: boolean;
    filter?: string;
    searchLabel?: string;
    searchPlaceholder?: string;
    emptyText?: string;
    collapsedKeys?: ReadonlySet<string>;
  }>(),
  {
    createBusy: false,
    searchable: false,
    filter: "",
  },
);

const emit = defineEmits<{
  select: [item: SessionExplorerItem];
  create: [];
  "update:filter": [value: string];
  toggleGroup: [key: string, expanded: boolean];
}>();

const localCollapsed = reactive(new Map<string, boolean>());

const isExpanded = (group: SessionExplorerGroup): boolean => {
  if (!group.collapsible) return true;
  if (props.collapsedKeys) return !props.collapsedKeys.has(group.key);
  if (localCollapsed.has(group.key)) return !localCollapsed.get(group.key);
  return group.defaultExpanded ?? true;
};

const toggle = (group: SessionExplorerGroup) => {
  if (!group.collapsible) return;
  const nextExpanded = !isExpanded(group);
  if (!props.collapsedKeys) localCollapsed.set(group.key, !nextExpanded);
  emit("toggleGroup", group.key, nextExpanded);
};

const hasAnyItems = computed(() => props.groups.some((group) => group.items.length > 0));
</script>

<template>
  <nav class="mui-session-explorer" :aria-label="ariaLabel">
    <slot name="header" />
    <UiButton
      v-if="createLabel"
      variant="primary"
      :class="['mui-session-create', createClass]"
      :disabled="createBusy"
      @click="emit('create')"
    >{{ createLabel }}</UiButton>
    <label v-if="searchable" class="mui-session-search">
      <span class="mui-sr-only">{{ searchLabel || searchPlaceholder }}</span>
      <input
        type="search"
        :value="filter"
        :placeholder="searchPlaceholder || searchLabel"
        @input="emit('update:filter', ($event.target as HTMLInputElement).value)"
      >
    </label>
    <slot name="toolbar" />
    <div v-if="$slots.empty && !hasAnyItems" class="mui-session-empty">
      <slot name="empty" />
    </div>
    <p v-else-if="emptyText && !hasAnyItems" class="mui-session-empty">{{ emptyText }}</p>
    <template v-for="group in groups" :key="group.key">
      <button
        v-if="group.label && group.collapsible"
        type="button"
        class="mui-session-group-toggle"
        :data-current="group.current ? 'true' : undefined"
        :aria-expanded="isExpanded(group)"
        :title="group.tooltip"
        @click="toggle(group)"
      >
        <UiIcon :name="isExpanded(group) ? 'chevronDown' : 'chevronRight'" :size="12" />
        <UiIcon name="folder" :size="13" />
        <span class="mui-session-group-name">{{ group.label }}</span>
        <span v-if="group.count !== undefined"
          class="mui-session-group-count">{{ group.count }}</span>
      </button>
      <h2 v-else-if="group.label" class="mui-session-group-heading" :title="group.tooltip">
        {{ group.label }}
      </h2>
      <template v-if="isExpanded(group)">
        <template v-for="item in group.items" :key="item.id">
          <div
            v-if="$slots['item-actions']"
            class="mui-session-row"
            :data-active="item.active ? 'true' : undefined"
            :data-vscode-context="item.context"
          >
            <button
              type="button"
              class="mui-session-item"
              :title="item.tooltip"
              :data-run-state="item.state"
              :data-busy="item.busy ? 'true' : undefined"
              :aria-current="item.active ? 'page' : undefined"
              @click="emit('select', item)"
            >
              <strong class="mui-session-title"><UiIcon
                v-if="item.branch"
                name="branch"
                :size="12"
              />{{ item.title }}</strong>
              <small class="mui-session-subtitle">{{ item.subtitle }}</small>
            </button>
            <span class="mui-session-row-actions">
              <slot name="item-actions" :item="item" />
            </span>
          </div>
          <button
            v-else
            type="button"
            class="mui-session-item"
            :title="item.tooltip"
            :data-run-state="item.state"
            :data-busy="item.busy ? 'true' : undefined"
            :data-vscode-context="item.context"
            :aria-current="item.active ? 'page' : undefined"
            @click="emit('select', item)"
          >
            <strong class="mui-session-title"><UiIcon
              v-if="item.branch"
              name="branch"
              :size="12"
            />{{ item.title }}</strong>
            <small class="mui-session-subtitle">{{ item.subtitle }}</small>
          </button>
        </template>
      </template>
    </template>
    <footer v-if="$slots.footer" class="mui-session-footer">
      <slot name="footer" />
    </footer>
  </nav>
</template>

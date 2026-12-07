<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from "vue";
import type { ActionMenuItem } from "./contracts.ts";
import UiButton from "./UiButton.vue";
import UiIcon from "./UiIcon.vue";

const props = withDefaults(
  defineProps<{
    label: string;
    items: readonly ActionMenuItem[];
    open?: boolean;
    disabled?: boolean;
  }>(),
  {
    open: undefined,
    disabled: false,
  },
);

const emit = defineEmits<{
  select: [id: string];
  "update:open": [open: boolean];
}>();

const anchorRef = ref<HTMLElement | null>(null);
const menuRef = ref<HTMLElement | null>(null);
const internalOpen = ref(false);
const menuStyle = ref<Record<string, string>>({});

const isOpen = computed(() => (props.open === undefined ? internalOpen.value : props.open));

const setOpen = (next: boolean) => {
  if (props.open === undefined) internalOpen.value = next;
  emit("update:open", next);
};

const focusTrigger = () => {
  anchorRef.value?.querySelector<HTMLButtonElement>(".mui-menu-trigger")?.focus();
};

const positionMenu = () => {
  const trigger = anchorRef.value?.querySelector<HTMLElement>(".mui-menu-trigger");
  const menu = menuRef.value;
  if (!trigger || !menu) return;
  const rect = trigger.getBoundingClientRect();
  const menuRect = menu.getBoundingClientRect();
  const margin = 8;
  const gap = 4;
  const width = Math.max(menuRect.width, 160);
  const height = menuRect.height;
  const viewportWidth = globalThis.innerWidth || 0;
  const viewportHeight = globalThis.innerHeight || 0;

  let left = rect.right - width;
  if (left < margin) left = Math.max(margin, rect.left);
  if (viewportWidth > 0 && left + width > viewportWidth - margin) {
    left = Math.max(margin, viewportWidth - width - margin);
  }

  let top = rect.bottom + gap;
  if (
    viewportHeight > 0 && top + height > viewportHeight - margin &&
    rect.top - gap - height >= margin
  ) {
    top = rect.top - gap - height;
  }

  menuStyle.value = {
    left: `${Math.round(left)}px`,
    top: `${Math.round(top)}px`,
  };
};

const onDocumentPointerDown = (event: PointerEvent) => {
  const target = event.target as Node | null;
  if (target && anchorRef.value?.contains(target)) return;
  setOpen(false);
};

const onDocumentKeyDown = (event: KeyboardEvent) => {
  if (event.key === "Escape") {
    event.preventDefault();
    event.stopPropagation();
    setOpen(false);
    focusTrigger();
  }
};

const onViewportChange = () => {
  setOpen(false);
};

const detachListeners = () => {
  document.removeEventListener("pointerdown", onDocumentPointerDown, true);
  document.removeEventListener("keydown", onDocumentKeyDown, true);
  globalThis.removeEventListener("scroll", onViewportChange, true);
  globalThis.removeEventListener("resize", onViewportChange);
};

watch(
  isOpen,
  async (open) => {
    detachListeners();
    if (!open) return;
    await nextTick();
    positionMenu();
    const first = menuRef.value?.querySelector<HTMLButtonElement>(
      ".mui-menu-item:not(:disabled)",
    );
    first?.focus();
    document.addEventListener("pointerdown", onDocumentPointerDown, true);
    document.addEventListener("keydown", onDocumentKeyDown, true);
    globalThis.addEventListener("scroll", onViewportChange, true);
    globalThis.addEventListener("resize", onViewportChange);
  },
  { immediate: true },
);

onBeforeUnmount(detachListeners);

const toggle = () => {
  if (props.disabled) return;
  setOpen(!isOpen.value);
};

const choose = (item: ActionMenuItem) => {
  if (item.disabled) return;
  setOpen(false);
  focusTrigger();
  emit("select", item.id);
};

const onMenuKeyDown = (event: KeyboardEvent) => {
  const buttons = [
    ...(menuRef.value?.querySelectorAll<HTMLButtonElement>(".mui-menu-item:not(:disabled)") ?? []),
  ];
  if (buttons.length === 0) return;
  const index = buttons.indexOf(document.activeElement as HTMLButtonElement);
  if (event.key === "ArrowDown") {
    event.preventDefault();
    buttons[(index + 1 + buttons.length) % buttons.length]?.focus();
  } else if (event.key === "ArrowUp") {
    event.preventDefault();
    buttons[(index - 1 + buttons.length) % buttons.length]?.focus();
  } else if (event.key === "Home") {
    event.preventDefault();
    buttons[0]?.focus();
  } else if (event.key === "End") {
    event.preventDefault();
    buttons[buttons.length - 1]?.focus();
  } else if (event.key === "Tab") {
    setOpen(false);
  }
};
</script>

<template>
  <span ref="anchorRef" class="mui-menu-anchor">
    <UiButton
      variant="ghost"
      icon="more"
      :icon-size="14"
      class="mui-menu-trigger"
      aria-haspopup="menu"
      :aria-expanded="isOpen"
      :aria-label="label"
      :title="label"
      :disabled="disabled"
      @click.stop="toggle"
    />
    <div
      v-if="isOpen"
      ref="menuRef"
      class="mui-menu"
      role="menu"
      :aria-label="label"
      :style="menuStyle"
      @keydown="onMenuKeyDown"
      @click.stop
    >
      <button
        v-for="item in items"
        :key="item.id"
        type="button"
        role="menuitem"
        class="mui-menu-item"
        :disabled="item.disabled"
        @click="choose(item)"
      ><UiIcon v-if="item.icon" :name="item.icon" :size="13" />{{ item.label }}</button>
    </div>
  </span>
</template>

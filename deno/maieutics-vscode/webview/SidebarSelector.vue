<script setup lang="ts">
import { nextTick, onBeforeUnmount, ref } from "vue";
import { type IconName, UiButton, UiIcon } from "../../maieutics-ui/mod.ts";

const props = defineProps<{
  label: string;
  value: string;
  valueLabel: string;
  options: readonly { id: string; label: string; description?: string }[];
  icon: IconName;
}>();

const emit = defineEmits<{
  select: [id: string];
}>();

const open = ref(false);
const menuReady = ref(false);
const anchorRef = ref<HTMLElement | null>(null);
const menuRef = ref<HTMLElement | null>(null);
const menuStyle = ref<Record<string, string>>({});

const trigger = (): HTMLButtonElement | null | undefined =>
  anchorRef.value?.querySelector<HTMLButtonElement>(".vscode-filter-pill");

const positionMenu = () => {
  const button = trigger();
  const menu = menuRef.value;
  if (!button || !menu) return;
  const rect = button.getBoundingClientRect();
  const menuRect = menu.getBoundingClientRect();
  const margin = 8;
  const gap = 4;
  const width = Math.max(menuRect.width, 160);
  const viewportWidth = globalThis.innerWidth || 0;
  const viewportHeight = globalThis.innerHeight || 0;

  let left = rect.left;
  if (viewportWidth > 0 && left + width > viewportWidth - margin) {
    left = Math.max(margin, viewportWidth - width - margin);
  }
  if (left < margin) left = margin;

  let top = rect.bottom + gap;
  let maxHeight: number | undefined;
  if (viewportHeight > 0) {
    const availableBelow = Math.max(0, viewportHeight - margin - (rect.bottom + gap));
    const availableAbove = Math.max(0, rect.top - gap - margin);
    const preferredHeight = Math.min(
      menuRect.height,
      260,
      Math.max(0, viewportHeight - margin * 2),
    );
    if (preferredHeight <= availableBelow) {
      maxHeight = Math.min(260, availableBelow);
      top = rect.bottom + gap;
    } else if (preferredHeight <= availableAbove) {
      maxHeight = Math.min(260, availableAbove);
      top = rect.top - gap - preferredHeight;
    } else if (availableAbove > availableBelow) {
      maxHeight = Math.min(260, availableAbove);
      top = rect.top - gap - Math.min(menuRect.height, maxHeight);
    } else {
      maxHeight = Math.min(260, availableBelow);
      top = rect.bottom + gap;
    }
  }
  const style: Record<string, string> = {
    left: `${Math.round(left)}px`,
    top: `${Math.round(top)}px`,
    visibility: "visible",
  };
  if (maxHeight !== undefined) {
    style.maxHeight = `${Math.max(0, Math.floor(maxHeight))}px`;
  }
  menuStyle.value = style;
};

const options = (): HTMLButtonElement[] => [
  ...(menuRef.value?.querySelectorAll<HTMLButtonElement>(
    ".mui-menu-item:not(:disabled)",
  ) ?? []),
];

const focusSelected = () => {
  const items = options();
  const selected = items.find((item) => item.getAttribute("aria-checked") === "true");
  (selected ?? items[0])?.focus();
};

const onDocumentPointerDown = (event: PointerEvent) => {
  const target = event.target as Node | null;
  if (target && anchorRef.value?.contains(target)) return;
  close();
};

const onDocumentKeyDown = (event: KeyboardEvent) => {
  if (event.key !== "Escape") return;
  event.preventDefault();
  event.stopPropagation();
  close(true);
};

const onViewportChange = (event: Event) => {
  const menu = menuRef.value;
  if (menu && event.target instanceof Node && menu.contains(event.target)) return;
  close();
};

const detachListeners = () => {
  document.removeEventListener("pointerdown", onDocumentPointerDown, true);
  document.removeEventListener("keydown", onDocumentKeyDown, true);
  globalThis.removeEventListener("scroll", onViewportChange, true);
  globalThis.removeEventListener("resize", onViewportChange);
};

const close = (restoreFocus = false) => {
  if (!open.value) return;
  open.value = false;
  menuReady.value = false;
  detachListeners();
  if (restoreFocus) trigger()?.focus();
};

const openMenu = async () => {
  if (open.value) return;
  open.value = true;
  menuReady.value = false;
  menuStyle.value = { visibility: "hidden" };
  await nextTick();
  positionMenu();
  menuReady.value = true;
  await nextTick();
  focusSelected();
  document.addEventListener("pointerdown", onDocumentPointerDown, true);
  document.addEventListener("keydown", onDocumentKeyDown, true);
  globalThis.addEventListener("scroll", onViewportChange, true);
  globalThis.addEventListener("resize", onViewportChange);
};

const toggle = () => {
  if (open.value) close();
  else void openMenu();
};

const choose = (id: string) => {
  emit("select", id);
  close(true);
};

const onMenuKeyDown = (event: KeyboardEvent) => {
  const items = options();
  if (items.length === 0) return;
  const index = items.indexOf(document.activeElement as HTMLButtonElement);
  if (event.key === "ArrowDown") {
    event.preventDefault();
    items[(index + 1 + items.length) % items.length]?.focus();
  } else if (event.key === "ArrowUp") {
    event.preventDefault();
    items[(index - 1 + items.length) % items.length]?.focus();
  } else if (event.key === "Home") {
    event.preventDefault();
    items[0]?.focus();
  } else if (event.key === "End") {
    event.preventDefault();
    items[items.length - 1]?.focus();
  } else if (event.key === "Tab") {
    close();
  }
};

onBeforeUnmount(() => {
  detachListeners();
});
</script>

<template>
  <span ref="anchorRef" class="vscode-selector-anchor">
    <UiButton
      variant="composer"
      :icon="icon"
      class="vscode-filter-pill vscode-selector-trigger"
      :aria-label="`${label}: ${valueLabel}`"
      aria-haspopup="menu"
      :aria-expanded="open"
      :title="valueLabel"
      @click.stop="toggle"
      @keydown.down.prevent="openMenu"
    ><span class="vscode-filter-label">{{ valueLabel }}</span></UiButton>
    <div
      v-if="open"
      ref="menuRef"
      class="mui-menu vscode-selector-menu"
      role="menu"
      :aria-label="label"
      :style="menuStyle"
      :data-ready="menuReady ? 'true' : undefined"
      @keydown="onMenuKeyDown"
      @click.stop
    >
      <button
        v-for="option in props.options"
        :key="option.id"
        type="button"
        role="menuitemradio"
        class="mui-menu-item"
        :aria-checked="option.id === props.value"
        @click="choose(option.id)"
      >
        <span class="vscode-selector-check"><UiIcon
          v-if="option.id === props.value"
          name="check"
          :size="13"
        /></span><span class="vscode-selector-text">
          <span class="vscode-selector-label">{{ option.label }}</span>
          <span
            v-if="option.description"
            class="vscode-selector-description"
          >{{ option.description }}</span>
        </span>
      </button>
    </div>
  </span>
</template>

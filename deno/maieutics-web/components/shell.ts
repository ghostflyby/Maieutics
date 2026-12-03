import { identity, type Localizer } from "../localize.ts";
import { defineComponent, h, type PropType } from "vue";
/** Placement only: named slots become direct grid children, without per-slot wrapper elements. */
export const BrowserShell = defineComponent({
  name: "BrowserShell",
  props: { localize: { type: Function as PropType<Localizer>, default: identity } },
  setup(props, { slots }) {
    return () =>
      h(
        "section",
        { class: "mweb-shell", "aria-label": props.localize("会话工作区") },
        ["navigation", "header", "connection", "history", "requests", "composer", "inspector"]
          .flatMap((name) => slots[name]?.() ?? []),
      );
  },
});

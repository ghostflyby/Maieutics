import { defineComponent, h } from "vue";
/** Placement only: named slots become direct grid children, without per-slot wrapper elements. */
export const BrowserShell = defineComponent({
  name: "BrowserShell",
  setup(_, { slots }) {
    return () =>
      h(
        "section",
        { class: "mweb-shell", "aria-label": "会话工作区" },
        ["navigation", "header", "connection", "history", "requests", "composer", "inspector"]
          .flatMap((name) => slots[name]?.() ?? []),
      );
  },
});

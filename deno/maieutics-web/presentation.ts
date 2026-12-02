import { createOutputRenderer } from "../maieutics-output-client/mod.ts";
import type { ConversationHost } from "../maieutics-ui/mod.ts";

/** Reuse the shared passive Markdown/tool renderer; never select authored Vue execution. */
export function passiveHost(): { host: ConversationHost; dispose(): void } {
  const renderer = createOutputRenderer({
    offline: true,
    stylesheetUrl: "/ui/output.css",
    sendMessage(message) {
      if (message.type === "copy") {
        void navigator.clipboard.writeText(message.text).then(
          () => renderer.receive({ ...message, type: "copy-result", ok: true }),
          () => renderer.receive({ ...message, type: "copy-result", ok: false }),
        ).catch(() => console.error("Clipboard acknowledgement failed."));
      }
    },
  });
  return {
    host: {
      writeText: (text) => navigator.clipboard.writeText(text),
      mountBlock(element) {
        let id: string | undefined;
        let disposed = false;
        const navigate = (event: MouseEvent) => {
          const link = event.composedPath().find((node) => node instanceof HTMLAnchorElement);
          if (!(link instanceof HTMLAnchorElement)) return;
          const url = new URL(link.href, location.href);
          if (link.getAttribute("href")?.startsWith("#")) return;
          event.preventDefault();
          if (url.protocol === "http:" || url.protocol === "https:") {
            globalThis.open(
              url.href,
              "_blank",
              "noopener,noreferrer",
            );
          }
        };
        element.addEventListener("click", navigate);
        return {
          async render(entry, content, signal) {
            if (disposed) return;
            id = entry.id;
            const p = content.presentation;
            const value = p?.kind === "tool"
              ? { tools: [p.value] }
              : p?.kind === "snapshot-turn"
              ? p.value
              : { text: content.text, streaming: entry.state === "open" };
            await renderer.render({ id: entry.id, kind: "turn", value }, element, signal);
          },
          dispose() {
            if (disposed) return;
            disposed = true;
            element.removeEventListener("click", navigate);
            if (id) renderer.disposeOutput(id);
            element.replaceChildren();
          },
        };
      },
    },
    dispose() {
      renderer.dispose();
    },
  };
}

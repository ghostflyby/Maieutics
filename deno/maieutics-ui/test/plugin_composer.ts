import { ConversationRuntime, mountConversationComposer } from "../mod.ts";
import { FixtureConversation } from "../fixtures/conversation.ts";

function appeared(root: Element, selector: string, text: string) {
  return new Promise<void>((resolve) => {
    const check = () => {
      if (root.querySelector(selector)?.textContent?.includes(text)) {
        observer.disconnect();
        resolve();
      }
    };
    const observer = new MutationObserver(check);
    observer.observe(root, { childList: true, subtree: true, characterData: true });
    check();
  });
}

export async function runBrowserConformance() {
  const runtime = new ConversationRuntime("plugin", new FixtureConversation("plugin", 1));
  const view = runtime.attachView("plugin");
  const root = document.createElement("div");
  document.body.append(root);
  const queries: string[] = [];
  const mounted = mountConversationComposer(root, {
    view,
    onSubmit: () => {},
    actions: {
      complete(text, cursor) {
        queries.push(text);
        return Promise.resolve({
          tokenStart: 0,
          tokenEnd: cursor,
          matches: text === "@i" ? ["@issue/"] : text === "/rev" ? ["/review"] : [],
          attachments: text === "@issue/"
            ? [{ provider: "issue", name: "123", reference: "a".repeat(64) }]
            : [],
        });
      },
    },
  });
  try {
    const editor = root.querySelector("textarea");
    if (!editor) throw new Error("missing composer");
    const type = (input: HTMLTextAreaElement, text: string) => {
      input.value = text;
      input.setSelectionRange(text.length, text.length);
      input.dispatchEvent(new Event("input", { bubbles: true }));
    };
    const tab = () =>
      editor.dispatchEvent(
        new KeyboardEvent("keydown", { key: "Tab", bubbles: true, cancelable: true }),
      );
    type(editor, "/rev");
    await appeared(root, ".mui-completions button", "/review");
    tab();
    if (view.draft !== "/review") throw new Error("command insertion");
    await Promise.resolve();
    type(editor, "private draft @i");
    await appeared(root, ".mui-completions button", "@issue/");
    tab();
    await appeared(root, ".mui-completions button", "123");
    tab();
    await appeared(root, ".mui-context li", "123");
    const submission = view.captureSubmission();
    if (
      submission.context?.[0]?.kind !== "plugin" || submission.text.trim() !== "private draft" ||
      queries.some((q) => q.includes("private"))
    ) throw new Error("context selection boundary");
    return [
      "plugin command tab completion",
      "private mention queries and structured attachment selection",
    ];
  } finally {
    mounted.unmount();
    view.dispose();
    await runtime.dispose();
    root.remove();
  }
}

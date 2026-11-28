import * as vscode from "vscode";
import { ConversationPanel, SnapshotEditorType } from "../../conversationPanels.ts";
import { parseNotebook, serializeNotebook } from "../../notebookFormat.ts";
import { SnapshotConversation } from "../../snapshotConversation.ts";

export async function testSnapshotEditorAsync(root: vscode.Uri): Promise<void> {
  const extension = vscode.extensions.getExtension("ghostflyby.maieutics-vscode");
  if (!extension) throw new Error("Maieutics extension missing");
  await extension.activate();
  const uri = vscode.Uri.joinPath(root, "existing.maieuticsnb");
  const bytes = serializeNotebook({
    maieutics: "maieutics-notebook",
    version: 1,
    session: { serverSessionId: "a".repeat(32) },
    cells: [
      { kind: "markdown", text: "## Saved note" },
      {
        kind: "agent",
        text: "Saved prompt",
        output: {
          text: "## Saved answer\n\n| Label | Status |\n| --- | --- |\n| Report | Ready |",
          repl: [{
            displayId: "saved-output",
            data: {
              "application/vnd.maieutics.vue+json": {
                version: 1,
                source: "<script>bad()</script>",
              },
              "text/plain": "Saved display",
            },
          }],
        },
      },
    ],
  });
  await vscode.workspace.fs.writeFile(uri, bytes);
  await vscode.commands.executeCommand("vscode.open", uri);
  const tab = vscode.window.tabGroups.activeTabGroup.activeTab;
  if (!(tab?.input instanceof vscode.TabInputCustom) || tab.input.viewType !== SnapshotEditorType) {
    throw new Error("Opening a .maieuticsnb file must select the conversation editor by default");
  }
  await vscode.window.tabGroups.close(tab);

  const panel = vscode.window.createWebviewPanel(
    "maieutics.snapshot-test",
    "Snapshot conformance",
    vscode.ViewColumn.Active,
  );
  const closing: Promise<void>[] = [];
  const verdict = Promise.withResolvers<void>();
  const subscription = panel.webview.onDidReceiveMessage((message) => {
    if (message.snapshotResult === "ok") verdict.resolve();
    else if (typeof message.snapshotResult === "string") {
      verdict.reject(new Error(message.snapshotResult));
    }
  });
  const timeout = setTimeout(() => verdict.reject(new Error("Snapshot did not render")), 20_000);
  try {
    new ConversationPanel(
      panel,
      extension.extensionUri,
      "offline-test",
      () => {
        verdict.reject(new Error("Opening saved history must never start the kernel"));
        return Promise.reject(new Error("Unexpected kernel access"));
      },
      (message) => verdict.reject(new Error(message)),
      (task) => closing.push(task),
      (html) => {
        const nonce = /nonce="([^"]+)"/.exec(html)?.[1];
        return html.replace(
          "</body>",
          `<script nonce="${nonce}">
          const original = acquireVsCodeApi;
          let api;
          acquireVsCodeApi = () => (api = original());
          const config = JSON.parse(document.getElementById("configuration").textContent);
          const locale = document.documentElement.lang.toLowerCase();
          const expectedStatus = locale === "zh-cn" ? "只读快照" : "Read-only snapshot";
          const bound = setTimeout(() => api.postMessage({
            snapshotResult: "Saved headings, table and display did not appear in the shared history"
          }), 10000);
          const inspect = () => {
            const blocks = [...document.querySelectorAll("[data-markdown-index]")];
            const markup = blocks.map(node => node.shadowRoot ?? node);
            if (!markup.some(node => node.querySelector("h2")?.textContent === "Saved answer" &&
                node.querySelector("td")?.textContent === "Report") ||
                !markup.some(node => node.querySelector("h2")?.textContent === "Saved note") ||
                !markup.some(node => node.querySelector("p")?.textContent === "Saved display")) return;
            observer.disconnect();
            clearTimeout(bound);
            if (document.getElementById("composer") || document.getElementById("cancel") ||
                document.getElementById("status").textContent !== expectedStatus) {
              api.postMessage({ snapshotResult: "The saved file must show localized, readonly history" });
              return;
            }
            const id = 100000;
            window.addEventListener("message", ({ data }) => {
              if (data?.id === id) api.postMessage({ snapshotResult: data.error ? "ok" :
                "Snapshot host accepted a live submission" });
            });
            api.postMessage({ ...config, id, method: "submit", params: { text: "unexpected" } });
          };
          const observer = new MutationObserver(inspect);
          observer.observe(document.getElementById("history"), { childList: true, subtree: true });
          inspect();
        </script></body>`,
        );
      },
      new SnapshotConversation("offline-test", parseNotebook(bytes)),
    );
    await verdict.promise;
  } finally {
    clearTimeout(timeout);
    subscription.dispose();
    panel.dispose();
    await Promise.all(closing);
  }
}

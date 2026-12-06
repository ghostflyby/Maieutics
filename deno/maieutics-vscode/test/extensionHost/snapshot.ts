import * as vscode from "vscode";
import { createServer } from "node:http";
import { SnapshotEditorType } from "../../conversationPanels.ts";
import { serializeNotebook } from "../../../maieutics-frontend/notebookFormat.ts";
import { openWorkbenchProbe } from "./workbenchProbe.ts";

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
              "text/plain": "Saved **display**\n  [literal](https://example.invalid)",
            },
          }],
        },
      },
    ],
  });
  await vscode.workspace.fs.writeFile(uri, bytes);
  const signal = AbortSignal.timeout(20_000);
  const probe = await openWorkbenchProbe(signal);
  const contactedKernel = Promise.withResolvers<never>();
  const server = createServer((_request, response) => {
    response.writeHead(500);
    response.end();
    contactedKernel.reject(
      new Error("Opening the registered snapshot editor contacted the kernel"),
    );
  });
  // Observe immediately, including errors raised during the open command.
  void contactedKernel.promise.catch(() => {});
  const settings = vscode.workspace.getConfiguration("maieutics");
  const previous = settings.inspect<string>("discoveryFile")?.workspaceValue;
  let tab: vscode.Tab | undefined;
  try {
    await new Promise<void>((resolve, reject) => {
      server.once("error", reject);
      server.listen(0, "127.0.0.1", () => resolve());
    });
    const address = server.address();
    if (address === null || typeof address === "string") {
      throw new Error("Kernel probe must use TCP");
    }
    const discovery = vscode.Uri.joinPath(root, "snapshot-kernel-probe.json");
    await vscode.workspace.fs.writeFile(
      discovery,
      new TextEncoder().encode(JSON.stringify({
        version: 1,
        url: `http://127.0.0.1:${address.port}`,
        token: "snapshot-probe",
        pid: 0,
      })),
    );
    await settings.update("discoveryFile", discovery.fsPath, vscode.ConfigurationTarget.Workspace);
    await vscode.commands.executeCommand("vscode.open", uri);
    tab = vscode.window.tabGroups.activeTabGroup.activeTab;
    if (
      !(tab?.input instanceof vscode.TabInputCustom) || tab.input.viewType !== SnapshotEditorType
    ) {
      throw new Error("Opening a .maieuticsnb file must select the conversation editor by default");
    }
    const inspected = probe.inspect(
      `new Promise(resolve => {
      const deadline = performance.now() + 10000;
      const inspect = () => {
        const doc = document.getElementById("configuration") ? document :
          [...document.querySelectorAll("iframe")].map(frame => frame.contentDocument)
            .find(frame => frame?.getElementById("configuration"));
        const configuration = doc?.getElementById("configuration");
        const config = configuration && JSON.parse(configuration.textContent);
        const status = doc?.getElementById("status")?.textContent;
        const markup = [...(doc?.querySelectorAll("[data-markdown-index]") ?? [])]
          .map(node => node.shadowRoot ?? node);
        if (config && config.readonly !== true) {
          return resolve({ snapshot: true, problem: "The registered editor mounted a live conversation" });
        }
        const visible = markup.some(node => node.querySelector("h2")?.textContent === "Saved answer" &&
            node.querySelector("td")?.textContent === "Report") &&
          markup.some(node => node.querySelector("h2")?.textContent === "Saved note") &&
          [...(doc?.querySelectorAll("pre.maieutics-plain-output") ?? [])].some(node =>
            node.textContent === "Saved **display**\\n  [literal](https://example.invalid)" &&
            node.childElementCount === 0 &&
            doc.defaultView.getComputedStyle(node).whiteSpace === "pre-wrap");
        if (visible) {
          const expectedStatus = doc.documentElement.lang.toLowerCase() === "zh-cn"
            ? "只读快照" : "Read-only snapshot";
          const valid = !doc.getElementById("composer") &&
            !doc.getElementById("cancel") && status === expectedStatus;
          return resolve({ snapshot: true, problem: valid ? "" : "Expected localized readonly history" });
        }
        if (performance.now() > deadline) {
          return resolve(config ? { snapshot: true, problem: "Saved history did not render (" +
            status + ", visible markup: " + markup.map(node => node.textContent).join("|") + ")" } : null);
        }
        requestAnimationFrame(inspect);
      };
      inspect();
    })`,
      (value): value is { snapshot: true; problem: string } =>
        typeof value === "object" && value !== null && "snapshot" in value,
    );
    const result = await Promise.race([inspected, contactedKernel.promise]);
    if (result.problem) throw new Error(result.problem);
  } finally {
    probe.dispose();
    if (tab) await vscode.window.tabGroups.close(tab);
    await settings.update("discoveryFile", previous, vscode.ConfigurationTarget.Workspace);
    server.closeAllConnections();
    await new Promise<void>((resolve) => server.close(() => resolve()));
  }
}

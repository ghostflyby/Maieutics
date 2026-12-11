import * as vscode from "vscode";
import type { MemoryNote } from "../maieutics-frontend/frontendMemory.ts";
import type { FrontendClient } from "./client.ts";
import { escapeHtml } from "./conversationChrome.ts";

const maximumNoteCharacters = 4000;

export async function showMemoryInspector(
  client: FrontendClient,
  sessionId: string,
): Promise<void> {
  const panel = vscode.window.createWebviewPanel(
    "maieutics.memory",
    "Maieutics Memory",
    vscode.ViewColumn.Active,
    { enableScripts: true, localResourceRoots: [] },
  );
  const owner = new AbortController();
  const memory = client.memory(sessionId, owner.signal);
  let notes: MemoryNote[] = [];
  let busy = false;
  const refresh = async () => {
    notes = (await memory.list()).notes;
    if (!owner.signal.aborted) panel.webview.html = inspectorHtml(notes);
  };

  const receive = panel.webview.onDidReceiveMessage(async (message: unknown) => {
    if (busy || owner.signal.aborted || typeof message !== "object" || message === null) return;
    const { action, id, scope, text } = message as Record<string, unknown>;
    const note = notes.find((entry) => entry.id === id && entry.scope === scope);
    busy = true;
    try {
      if (action === "remove" && note) {
        const answer = await vscode.window.showWarningMessage(
          "Delete this memory note?",
          { modal: true },
          "Delete",
        );
        if (answer !== "Delete" || owner.signal.aborted) return;
        await memory.remove(note);
      } else if (
        action === "save" && (scope === "user" || scope === "project") &&
        (id === "" || note) &&
        typeof text === "string" && text.trim() && text.length <= maximumNoteCharacters
      ) {
        await memory.write({ scope, id: note?.id, text });
      } else if (action !== "refresh") {
        return;
      }
      await refresh();
    } catch (error) {
      if (!owner.signal.aborted) {
        await vscode.window.showErrorMessage(
          error instanceof Error ? error.message : "Could not update memory.",
        );
      }
    } finally {
      busy = false;
    }
  });
  panel.onDidDispose(() => {
    owner.abort();
    receive.dispose();
  });

  try {
    panel.webview.html = inspectorHtml([]);
    busy = true;
    await refresh();
  } catch (error) {
    if (!owner.signal.aborted) {
      panel.dispose();
      throw error;
    }
  } finally {
    busy = false;
  }
}

function inspectorHtml(notes: readonly MemoryNote[]): string {
  const nonce = crypto.randomUUID();
  const rows = notes.map((note) =>
    `<form data-id="${escapeHtml(note.id)}">
      <label>${note.scope === "user" ? "User note" : "Project note"}
        <textarea name="text" maxlength="${maximumNoteCharacters}" required>${
      escapeHtml(note.text)
    }</textarea>
      </label>
      <input name="scope" type="hidden" value="${escapeHtml(note.scope)}">
      <button type="submit">Save note</button>
      <button type="button" data-remove>Delete note</button>
    </form>`
  ).join("");
  return `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <meta http-equiv="Content-Security-Policy"
        content="default-src 'none'; base-uri 'none'; form-action 'none'; script-src 'nonce-${nonce}'; style-src 'nonce-${nonce}'">
  <meta name="viewport" content="width=device-width, initial-scale=1">
  <title>Maieutics Memory</title>
  <style nonce="${nonce}">
    body { max-width: 52rem; margin: 1rem auto; padding: 0 1rem; }
    form { margin-block: 1rem; border-top: 1px solid var(--vscode-panel-border); padding-top: 1rem; }
    label { display: block; }
    textarea { box-sizing: border-box; width: 100%; min-height: 5rem; margin-block: .5rem; }
    textarea, select { color: var(--vscode-input-foreground); background: var(--vscode-input-background); }
    button { color: var(--vscode-button-foreground); background: var(--vscode-button-background); }
  </style>
</head>
<body>
  <h1>Persistent memory</h1>
  <button id="refresh" type="button">Refresh</button>
  <form data-id="">
    <label>Scope <select name="scope">
      <option value="project">Project</option>
      <option value="user">User</option>
    </select></label>
    <label>New note <textarea name="text" maxlength="${maximumNoteCharacters}" required></textarea></label>
    <button type="submit">Add note</button>
  </form>
  ${rows || "<p>No memory notes.</p>"}
  <script nonce="${nonce}">
    const api = acquireVsCodeApi();
    const send = (form, action) => {
      const data = new FormData(form);
      api.postMessage({ action, id: form.dataset.id, scope: data.get("scope"), text: data.get("text") });
    };
    document.querySelector("#refresh").addEventListener("click", () => api.postMessage({ action: "refresh" }));
    document.querySelectorAll("form").forEach((form) => {
      form.addEventListener("submit", (event) => {
        event.preventDefault();
        send(form, "save");
      });
      form.querySelector("[data-remove]")?.addEventListener("click", () => send(form, "remove"));
    });
  </script>
</body>
</html>`;
}

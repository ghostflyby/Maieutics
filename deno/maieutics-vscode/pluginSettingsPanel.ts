import { randomUUID } from "node:crypto";
import * as vscode from "vscode";
import { escapeHtml } from "./conversationChrome.ts";
import type { FrontendClient } from "./client.ts";
import {
  type PluginSettingsRpcRequest,
  type PluginSettingsRpcResponse,
  readPluginSettingsRpcRequest,
} from "./pluginSettingsProtocol.ts";

/** Singleton webview panel hosting schema-driven plugin settings forms in VS Code. */
export class PluginSettingsPanel implements vscode.Disposable {
  private panel?: vscode.WebviewPanel;
  private generation = "";
  private owner?: AbortController;
  private listeners: vscode.Disposable[] = [];

  constructor(
    private readonly extensionUri: vscode.Uri,
    private readonly clientOf: () => Promise<FrontendClient>,
    private readonly onChanged?: () => void,
  ) {}

  show(pluginId?: string): void {
    if (this.panel) {
      const panel = this.panel;
      panel.reveal(vscode.ViewColumn.Active);
      if (pluginId) {
        this.detach();
        this.attach(panel, pluginId);
      }
      return;
    }
    this.attach(
      vscode.window.createWebviewPanel(
        "maieutics.pluginSettings",
        "Maieutics: Plugin Settings",
        vscode.ViewColumn.Active,
        {
          enableScripts: true,
          retainContextWhenHidden: true,
          localResourceRoots: [vscode.Uri.joinPath(this.extensionUri, "dist", "webview")],
        },
      ),
      pluginId,
    );
  }

  private attach(panel: vscode.WebviewPanel, pluginId?: string): void {
    const generation = randomUUID();
    this.generation = generation;
    const owner = new AbortController();
    this.owner = owner;
    this.panel = panel;
    this.listeners.push(
      panel.webview.onDidReceiveMessage((value: unknown) => {
        const request = readPluginSettingsRpcRequest(value, generation);
        if (request) void this.handleRequest(panel, request, owner.signal);
      }),
      panel.onDidDispose(() => {
        if (this.panel === panel) this.detach();
      }),
    );
    panel.webview.html = this.documentHtml(panel.webview, generation, pluginId);
  }

  dispose(): void {
    const panel = this.panel;
    this.detach();
    panel?.dispose();
  }

  private detach(): void {
    this.owner?.abort();
    this.owner = undefined;
    for (const listener of this.listeners) listener.dispose();
    this.listeners = [];
    this.panel = undefined;
    this.generation = "";
  }

  private async handleRequest(
    panel: vscode.WebviewPanel,
    request: PluginSettingsRpcRequest,
    signal: AbortSignal,
  ): Promise<void> {
    const reply = (ok: boolean, payload: { result?: unknown; error?: string }) => {
      if (signal.aborted || this.panel !== panel || this.generation !== request.generation) return;
      const message: PluginSettingsRpcResponse = {
        version: 1,
        generation: request.generation,
        id: request.id,
        ok,
        ...(ok ? { result: payload.result } : { error: payload.error }),
      };
      void Promise.resolve(panel.webview.postMessage(message)).catch(() => {});
    };
    try {
      reply(true, { result: await this.dispatch(request, signal) });
    } catch (error) {
      reply(false, { error: error instanceof Error ? error.message : String(error) });
    }
  }

  private async dispatch(
    request: PluginSettingsRpcRequest,
    signal: AbortSignal,
  ): Promise<unknown> {
    const params = request.params ?? {};
    switch (request.method) {
      case "loadPlugins": {
        const client = await this.clientOf();
        const session = await client.session(signal);
        const snapshot = await client.management(session.id, signal).status();
        return { plugins: snapshot.plugins };
      }
      case "savePluginSettings": {
        const pluginId = requireString(params.pluginId, "pluginId");
        const settings = params.settings;
        if (!settings || typeof settings !== "object" || Array.isArray(settings)) {
          throw new Error("Plugin settings must be a JSON object.");
        }
        const client = await this.clientOf();
        const session = await client.session(signal);
        const result = await client.management(session.id, signal)
          .updatePluginSettings(pluginId, settings as Record<string, unknown>);
        this.onChanged?.();
        return result;
      }
      case "changed": {
        this.onChanged?.();
        return null;
      }
    }
  }

  private documentHtml(
    webview: vscode.Webview,
    generation: string,
    pluginId?: string,
  ): string {
    const uri = (name: string) =>
      webview.asWebviewUri(vscode.Uri.joinPath(this.extensionUri, "dist", "webview", name))
        .toString();
    const nonce = randomUUID();
    const config = JSON.stringify({
      version: 1,
      generation,
      ...(pluginId ? { pluginId } : {}),
    }).replaceAll("<", "\\u003c");
    const localization = JSON.stringify(vscode.l10n.bundle ?? {}).replaceAll("<", "\\u003c");
    return `<!doctype html><html lang="${escapeHtml(vscode.env.language)}"><head>
<meta charset="UTF-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'nonce-${nonce}'; style-src ${webview.cspSource} 'unsafe-inline'; font-src ${webview.cspSource};">
<link rel="stylesheet" href="${uri("conversation.css")}"><link rel="stylesheet" href="${
      uri("conversationTheme.css")
    }">
</head><body><main id="plugin-settings-app" aria-label="Maieutics plugin settings"></main>
<script id="localization" nonce="${nonce}" type="application/json">${localization}</script>
<script id="configuration" nonce="${nonce}" type="application/json">${config}</script>
<script type="module" nonce="${nonce}" src="${uri("pluginSettings.js")}"></script>
</body></html>`;
  }
}

function requireString(value: unknown, field: string): string {
  if (typeof value !== "string" || value.trim().length === 0) {
    throw new Error(`Missing required field '${field}'.`);
  }
  return value.trim();
}

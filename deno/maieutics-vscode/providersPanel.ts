import { randomUUID } from "node:crypto";
import * as vscode from "vscode";
import type {
  ProviderProfileBatchRequest,
  ProviderProfileUpsertRequest,
  ProviderSourceUpsertRequest,
} from "../maieutics-frontend/frontendProtocol.ts";
import type { FrontendClient } from "./client.ts";
import { escapeHtml } from "./conversationChrome.ts";
import {
  type ProvidersRpcRequest,
  type ProvidersRpcResponse,
  type ProvidersTab,
  readProvidersRpcRequest,
} from "./providersProtocol.ts";

/** Singleton WebviewPanel hosting the shared API & Providers management view inside VS Code. */
export class ProvidersPanel implements vscode.Disposable {
  private panel?: vscode.WebviewPanel;
  private generation = "";
  private owner?: AbortController;
  private listeners: vscode.Disposable[] = [];

  constructor(
    private readonly extensionUri: vscode.Uri,
    private readonly clientOf: () => Promise<FrontendClient>,
    private readonly onChanged?: () => void,
  ) {}

  show(initialTab: ProvidersTab = "chatgpt"): void {
    if (this.panel) {
      this.panel.reveal(vscode.ViewColumn.Active);
      void Promise.resolve(
        this.panel.webview.postMessage({
          version: 1,
          generation: this.generation,
          event: "selectTab",
          tab: initialTab,
        }),
      ).catch(() => {});
      return;
    }

    const generation = randomUUID();
    this.generation = generation;
    const owner = new AbortController();
    this.owner = owner;

    const panel = vscode.window.createWebviewPanel(
      "maieutics.providers",
      "Maieutics: API & Providers",
      vscode.ViewColumn.Active,
      {
        enableScripts: true,
        retainContextWhenHidden: true,
        localResourceRoots: [vscode.Uri.joinPath(this.extensionUri, "dist", "webview")],
      },
    );
    this.panel = panel;

    this.listeners.push(
      panel.webview.onDidReceiveMessage((value: unknown) => {
        const request = readProvidersRpcRequest(value, generation);
        if (request) void this.handleRequest(panel, request, owner.signal);
      }),
      panel.onDidDispose(() => {
        if (this.panel === panel) this.detach();
      }),
    );

    panel.webview.html = this.documentHtml(panel.webview, generation, initialTab);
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
    request: ProvidersRpcRequest,
    signal: AbortSignal,
  ): Promise<void> {
    const reply = (ok: boolean, payload: { result?: unknown; error?: string }) => {
      if (signal.aborted || this.panel !== panel || this.generation !== request.generation) return;
      const message: ProvidersRpcResponse = {
        version: 1,
        generation: request.generation,
        id: request.id,
        ok,
        ...(ok ? { result: payload.result } : { error: payload.error }),
      };
      void Promise.resolve(panel.webview.postMessage(message)).catch(() => {});
    };

    try {
      const result = await this.dispatch(request, signal);
      reply(true, { result });
    } catch (error) {
      const detail = error instanceof Error ? error.message : String(error);
      reply(false, { error: detail });
    }
  }

  private async dispatch(
    request: ProvidersRpcRequest,
    signal: AbortSignal,
  ): Promise<unknown> {
    const params = request.params ?? {};
    switch (request.method) {
      case "openExternal": {
        const raw = typeof params.url === "string" ? params.url.trim() : "";
        let parsed: URL;
        try {
          parsed = new URL(raw);
        } catch {
          throw new Error("Invalid external URL.");
        }
        if (parsed.protocol !== "https:") {
          throw new Error("Only HTTPS URLs may be opened in the browser.");
        }
        await vscode.env.openExternal(vscode.Uri.parse(parsed.href));
        return null;
      }
      case "copyText": {
        if (typeof params.text === "string") {
          await vscode.env.clipboard.writeText(params.text);
        }
        return null;
      }
      case "confirm": {
        const message = typeof params.message === "string" ? params.message : "Confirm action?";
        const confirmLabel = typeof params.confirmLabel === "string" && params.confirmLabel.trim()
          ? params.confirmLabel.trim()
          : "Confirm";
        const answer = await vscode.window.showWarningMessage(
          message,
          { modal: true },
          confirmLabel,
        );
        return answer === confirmLabel;
      }
      case "changed": {
        this.onChanged?.();
        return null;
      }
      case "loadConfig": {
        const client = await this.clientOf();
        return await client.providerConfig(signal);
      }
      case "loadChatGpt": {
        const client = await this.clientOf();
        return await client.chatGptAccounts(signal);
      }
      case "upsertSource": {
        const client = await this.clientOf();
        const sourceId = requireString(params.sourceId, "sourceId");
        const body = params.request as ProviderSourceUpsertRequest;
        return await client.upsertProviderSource(sourceId, body, signal);
      }
      case "deleteSource": {
        const client = await this.clientOf();
        const sourceId = requireString(params.sourceId, "sourceId");
        const deleteProfiles = params.deleteProfiles === true;
        return await client.deleteProviderSource(sourceId, deleteProfiles, signal);
      }
      case "upsertProfile": {
        const client = await this.clientOf();
        const profileId = requireString(params.profileId, "profileId");
        const body = params.request as ProviderProfileUpsertRequest;
        return await client.upsertProviderProfile(profileId, body, signal);
      }
      case "batchUpdateProfiles": {
        const client = await this.clientOf();
        const body = params.request as ProviderProfileBatchRequest;
        return await client.batchUpdateProviderProfiles(body, signal);
      }
      case "deleteProfile": {
        const client = await this.clientOf();
        const profileId = requireString(params.profileId, "profileId");
        return await client.deleteProviderProfile(profileId, signal);
      }
      case "setDefaultProfile": {
        const client = await this.clientOf();
        const profileId = requireString(params.profileId, "profileId");
        return await client.setDefaultProviderProfile(profileId, signal);
      }
      case "discoverModels": {
        const client = await this.clientOf();
        const sourceId = requireString(params.sourceId, "sourceId");
        return await client.discoverModels(sourceId, signal);
      }
      case "probeEndpoint": {
        const client = await this.clientOf();
        const sourceId = requireString(params.sourceId, "sourceId");
        const model = typeof params.model === "string" && params.model.trim()
          ? params.model.trim()
          : undefined;
        return await client.probeModelEndpoint(sourceId, model, signal);
      }
      case "startChatGptLogin": {
        const client = await this.clientOf();
        const mode = params.mode === "device" ? "device" : "pkce";
        const account = typeof params.account === "string" && params.account.trim()
          ? params.account.trim()
          : undefined;
        return await client.startChatGptLogin({ mode, ...(account ? { account } : {}) }, signal);
      }
      case "pollChatGptLogin": {
        const client = await this.clientOf();
        const flowId = requireString(params.flowId, "flowId");
        return await client.chatGptLoginStatus(flowId, signal);
      }
      case "submitChatGptCallback": {
        const client = await this.clientOf();
        const flowId = requireString(params.flowId, "flowId");
        const callbackUrl = requireString(params.callbackUrl, "callbackUrl");
        return await client.submitChatGptCallback(flowId, callbackUrl, signal);
      }
      case "cancelChatGptLogin": {
        const client = await this.clientOf();
        const flowId = requireString(params.flowId, "flowId");
        await client.cancelChatGptLogin(flowId, signal);
        return null;
      }
      case "logoutChatGpt": {
        const client = await this.clientOf();
        const account = requireString(params.account, "account");
        await client.logoutChatGpt(account, signal);
        return null;
      }
    }
  }

  private documentHtml(
    webview: vscode.Webview,
    generation: string,
    initialTab: ProvidersTab,
  ): string {
    const uri = (name: string) =>
      webview.asWebviewUri(vscode.Uri.joinPath(this.extensionUri, "dist", "webview", name))
        .toString();
    const nonce = randomUUID();
    const config = JSON.stringify({
      version: 1,
      generation,
      initialTab,
    }).replaceAll("<", "\\u003c");
    const localization = JSON.stringify(vscode.l10n.bundle ?? {}).replaceAll("<", "\\u003c");
    return `<!doctype html><html lang="${escapeHtml(vscode.env.language)}"><head>
<meta charset="UTF-8"><meta name="viewport" content="width=device-width,initial-scale=1">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'nonce-${nonce}'; style-src ${webview.cspSource} 'unsafe-inline'; font-src ${webview.cspSource};">
<link rel="stylesheet" href="${uri("conversation.css")}"><link rel="stylesheet" href="${
      uri("conversationTheme.css")
    }">
</head><body><main id="providers-app" aria-label="Maieutics API and Providers"></main>
<script id="localization" nonce="${nonce}" type="application/json">${localization}</script>
<script id="configuration" nonce="${nonce}" type="application/json">${config}</script>
<script type="module" nonce="${nonce}" src="${uri("providers.js")}"></script>
</body></html>`;
  }
}

function requireString(value: unknown, field: string): string {
  if (typeof value !== "string" || value.trim().length === 0) {
    throw new Error(`Missing required field '${field}'.`);
  }
  return value.trim();
}

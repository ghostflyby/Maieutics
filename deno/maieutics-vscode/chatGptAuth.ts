import * as vscode from "vscode";
import type { FrontendClient } from "./client.ts";
import type { QuickInputCoordinator } from "./quickInput.ts";

export async function signInChatGpt(
  client: FrontendClient,
  quickInputs: QuickInputCoordinator,
  output: vscode.OutputChannel | undefined,
): Promise<void> {
  const owner = new AbortController();
  const turn = { signal: owner.signal };
  try {
    let mode: "pkce" | "device" = "pkce";
    if (vscode.env.remoteName) {
      const choice = await quickInputs.pick(
        [
          {
            id: "device",
            label: "Sign in with device code (recommended for remote)",
            description: "Enter a one-time code in any browser",
          },
          {
            id: "pkce",
            label: "Sign in with browser callback",
            description: "Requires localhost:1455 forwarding",
          },
        ],
        { title: "Sign in with ChatGPT" },
        undefined,
        turn,
      );
      if (!choice) return;
      mode = choice.id as "pkce" | "device";
    }

    let started;
    try {
      started = await client.startChatGptLogin({ mode }, owner.signal);
    } catch (error) {
      const message = error instanceof Error ? error.message : String(error);
      if (mode === "pkce" && message.includes("1455")) {
        const fallback = await vscode.window.showWarningMessage(
          `${message} Switch to device code sign-in?`,
          "Use Device Code",
          "Cancel",
        );
        if (fallback !== "Use Device Code") return;
        mode = "device";
        started = await client.startChatGptLogin({ mode: "device" }, owner.signal);
      } else {
        throw error;
      }
    }

    if (started.mode === "device") {
      const code = started.userCode ?? "";
      const url = started.verificationUrl ?? "https://auth.openai.com/codex/device";
      output?.appendLine(`ChatGPT device sign-in code: ${code}`);
      output?.appendLine(`Verification URL: ${url}`);
      void vscode.env.clipboard.writeText(code);
      const openAction = await vscode.window.showInformationMessage(
        `ChatGPT device code ${code} copied to clipboard. Open ${url} to authorize.`,
        "Open Verification Page",
        "Copy Code",
      );
      if (openAction === "Open Verification Page") {
        await vscode.env.openExternal(vscode.Uri.parse(url));
      } else if (openAction === "Copy Code") {
        await vscode.env.clipboard.writeText(code);
      }
    } else if (started.authorizeUrl) {
      output?.appendLine(`Opening ChatGPT sign-in URL: ${started.authorizeUrl}`);
      await vscode.env.openExternal(vscode.Uri.parse(started.authorizeUrl));
    }

    const settled = await vscode.window.withProgress(
      {
        location: vscode.ProgressLocation.Notification,
        title: "Waiting for ChatGPT sign-in to complete…",
        cancellable: true,
      },
      async (_progress, token) => {
        token.onCancellationRequested(() => {
          owner.abort();
          void client.cancelChatGptLogin(started.flowId).catch(() => {});
        });
        while (!owner.signal.aborted) {
          await delay(1500, owner.signal);
          if (owner.signal.aborted) return undefined;
          const status = await client.chatGptLoginStatus(started.flowId, owner.signal);
          if (status.status !== "pending") return status;
        }
        return undefined;
      },
    );

    if (!settled) return;
    if (settled.status === "completed") {
      const label = settled.accountSummary?.email || settled.account;
      output?.appendLine(`Signed in to ChatGPT subscription (${label}).`);
      try {
        await client.discoverModels("chatgpt", owner.signal);
      } catch {
        // Discovery is advisory; default synthetic profile is already active.
      }
      await vscode.window.showInformationMessage(
        `Maieutics: signed in to ChatGPT (${label}). Models are ready to use.`,
      );
    } else if (settled.status !== "cancelled") {
      await vscode.window.showErrorMessage(
        settled.errorDetail || settled.errorCode || "ChatGPT sign-in did not complete.",
      );
    }
  } catch (error) {
    if (!(error instanceof DOMException && error.name === "AbortError")) {
      await vscode.window.showErrorMessage(error instanceof Error ? error.message : String(error));
    }
  } finally {
    owner.abort();
  }
}

export async function signOutChatGpt(
  client: FrontendClient,
  quickInputs: QuickInputCoordinator,
  output: vscode.OutputChannel | undefined,
): Promise<void> {
  const owner = new AbortController();
  const turn = { signal: owner.signal };
  try {
    const state = await client.chatGptAccounts(owner.signal);
    if (state.accounts.length === 0) {
      await vscode.window.showInformationMessage("Maieutics: no ChatGPT account is signed in.");
      return;
    }

    let account = state.accounts[0].account;
    if (state.accounts.length > 1) {
      const picked = await quickInputs.pick(
        state.accounts.map((item) => ({
          id: item.account,
          label: item.email || item.account,
          description: item.planType ?? item.account,
        })),
        { title: "Select ChatGPT account to sign out" },
        undefined,
        turn,
      );
      if (!picked) return;
      account = picked.id;
    }

    const confirmed = await vscode.window.showWarningMessage(
      `Sign out of ChatGPT account '${account}' and remove its stored credentials?`,
      { modal: true },
      "Sign Out",
    );
    if (confirmed !== "Sign Out") return;

    await client.logoutChatGpt(account, owner.signal);
    output?.appendLine(`Signed out of ChatGPT subscription (${account}).`);
    await vscode.window.showInformationMessage(`Maieutics: signed out of ChatGPT (${account}).`);
  } catch (error) {
    if (!(error instanceof DOMException && error.name === "AbortError")) {
      await vscode.window.showErrorMessage(error instanceof Error ? error.message : String(error));
    }
  } finally {
    owner.abort();
  }
}

export async function showChatGptAuthStatus(
  client: FrontendClient,
  output: vscode.OutputChannel | undefined,
): Promise<void> {
  const owner = new AbortController();
  try {
    const state = await client.chatGptAccounts(owner.signal);
    output?.appendLine(
      `ChatGPT secret storage: ${state.storageBackend} (${
        state.isNativeProtected ? "native" : "restricted file"
      })`,
    );
    if (state.accounts.length === 0) {
      output?.appendLine("No ChatGPT subscription accounts are signed in.");
      output?.show();
      await vscode.window.showInformationMessage(
        "Maieutics: not signed in to ChatGPT. Run 'Maieutics: Sign in with ChatGPT' to start.",
      );
      return;
    }
    for (const account of state.accounts) {
      const status = account.needsReauth
        ? "reauth required"
        : account.signedIn
        ? "signed in"
        : "signed out";
      output?.appendLine(
        `- ${account.account}: ${status} (${account.email ?? "unknown email"}, plan: ${
          account.planType ?? "unknown"
        })`,
      );
    }
    output?.show();
  } catch (error) {
    await vscode.window.showErrorMessage(error instanceof Error ? error.message : String(error));
  } finally {
    owner.abort();
  }
}

function delay(ms: number, signal: AbortSignal): Promise<void> {
  return new Promise((resolve) => {
    const timer = setTimeout(resolve, ms);
    signal.addEventListener("abort", () => {
      clearTimeout(timer);
      resolve();
    }, { once: true });
  });
}

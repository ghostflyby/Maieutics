import * as vscode from "vscode";
import { createServer } from "node:http";
// @deno-types="@types/ws"
import { WebSocketServer } from "ws";
import { openWorkbenchProbe, waitForQuickPick, waitForQuickPickClosed } from "./workbenchProbe.ts";
import { waitForStartup } from "../../startupWait.ts";

function assert(value: unknown, message: string): asserts value {
  if (!value) throw new Error(message);
}

/** Exercises the activated extension's actual clientOf and folder-change handlers over HTTP. */
export async function testProjectRegistrationAsync(root: vscode.Uri): Promise<void> {
  const original = vscode.workspace.workspaceFolders ?? [];
  const bad = vscode.Uri.joinPath(root, "bad-project");
  const added = vscode.Uri.joinPath(root, "added-project");
  const discovery = vscode.Uri.joinPath(root, "registration-discovery.json");
  await vscode.workspace.fs.createDirectory(bad);
  await vscode.workspace.fs.createDirectory(added);
  const commands: string[] = [];
  const activeSession = "a".repeat(32);
  const mountedSession = "b".repeat(32);
  const newSession = "c".repeat(32);
  const splitSession = "e".repeat(32);
  const resumed: string[] = [];
  const submittedTurns: string[] = [];
  const submittedTurn = Promise.withResolvers<void>();
  let holdProfile = false;
  let profileAborted = true;
  let activeProfile: string | undefined;
  const profileRequested = Promise.withResolvers<void>();
  const profileGate = Promise.withResolvers<void>();
  const profileDone = Promise.withResolvers<void>();
  const profileObserved = Promise.withResolvers<void>();
  const mounts = new Map<string, ReturnType<typeof Promise.withResolvers<void>>>();
  const stored = [
    { id: activeSession, turns: 1, title: "Stored session" },
    { id: mountedSession, turns: 2, title: "Mounted session", parentSessionId: activeSession },
  ].map((session) => ({ ...session, createdAt: "2026-11-28", lastActivityAt: "2026-11-28" }));
  const info = (id: string) => ({
    ...stored.find((row) => row.id === id),
    id,
    turns: 0,
    persistenceEnabled: true,
    ...(activeProfile
      ? { overrideProfileId: activeProfile, effectiveProfileId: activeProfile }
      : {}),
  });
  let conversationSupported = true;
  let capabilitiesUnavailable = false;
  let capabilities = 0;
  let statuses = 0;
  let markAdded: () => void = () => {};
  const addedRegistered = new Promise<void>((resolve) => {
    markAdded = resolve;
  });
  const server = createServer((request, response) => {
    const reply = (status: number, value: unknown) => {
      response.writeHead(status, { "Content-Type": "application/json" });
      response.end(JSON.stringify(value));
    };
    if (request.headers.authorization !== "Bearer test-registration") return reply(401, {});
    if (request.url === "/v1/agent/capabilities") {
      capabilities++;
      if (capabilitiesUnavailable) {
        return reply(503, { code: "unavailable", message: "Kernel temporarily unavailable" });
      }
      return reply(200, {
        protocolVersion: 1,
        serverVersion: "test",
        workspaceRoot: root.fsPath + "-home",
        session: { id: activeSession, turns: 0, persistenceEnabled: false },
        ...(conversationSupported ? { conversationView: { version: 1 } } : {}),
        sessionProfile: { version: 1 },
      });
    }
    if (request.url === "/v1/status") {
      statuses++;
      return reply(200, { markdown: "Kernel remains usable" });
    }
    if (
      request.url === "/v1/agent/sessions" ||
      request.url?.startsWith("/v1/agent/sessions?") === true
    ) {
      return reply(200, request.method === "POST" ? info(newSession) : stored);
    }
    if (request.url === "/v1/model/profiles" || request.url?.startsWith("/v1/model/profiles?")) {
      return reply(200, [{ id: "test-profile", provider: "test", model: "test-model" }]);
    }
    if (
      request.method === "POST" &&
      /^\/v1\/agent\/sessions\/[a-f0-9]{32}\/turns$/.test(request.url ?? "")
    ) {
      let body = "";
      request.setEncoding("utf8");
      request.on("data", (chunk: string) => {
        body += chunk;
      });
      request.on("end", () => {
        const turn = JSON.parse(body) as { text?: string };
        submittedTurns.push(turn.text ?? "");
        submittedTurn.resolve();
        reply(202, { runId: "command-test-run" });
      });
      return;
    }
    if (
      request.method === "PUT" &&
      /^\/v1\/agent\/sessions\/[a-f0-9]{32}\/profile$/.test(request.url ?? "")
    ) {
      let aborted = false;
      request.on("aborted", () => aborted = true);
      response.on("close", () => {
        if (!response.writableEnded) aborted = true;
      });
      request.on("data", () => {});
      request.on("end", async () => {
        if (holdProfile) {
          profileRequested.resolve();
          await profileGate.promise;
        }
        profileAborted = aborted || response.destroyed;
        if (!profileAborted) {
          activeProfile = "test-profile";
          reply(200, {
            overrideProfileId: activeProfile,
            effectiveProfileId: activeProfile,
          });
        }
        profileDone.resolve();
      });
      return;
    }
    if (request.url === `/v1/agent/sessions/${mountedSession}/transcript`) {
      return reply(200, { sessionId: mountedSession, turns: [], version: 1 });
    }
    const addressed = /^\/v1\/agent\/sessions\/([a-f0-9]{32})(\/resume)?$/.exec(request.url ?? "");
    if (addressed) {
      if (addressed[2]) resumed.push(addressed[1]);
      else {
        mounts.get(addressed[1])?.resolve();
        if (addressed[1] === activeSession && activeProfile !== undefined) {
          profileObserved.resolve();
        }
      }
      return reply(200, info(addressed[1]));
    }
    if (request.url === "/v1/agent/commands") {
      let body = "";
      request.setEncoding("utf8");
      request.on("data", (chunk: string) => {
        body += chunk;
      });
      request.on("end", () => {
        const text = (JSON.parse(body) as { text: string }).text;
        commands.push(text);
        if (text === `%workspace open ${bad.fsPath}`) {
          reply(400, {
            code: "command_error",
            message: "Persistent project identity mismatch; close the link to recover",
          });
        } else {
          reply(200, { markdown: "registered" });
          if (text === `%workspace open ${added.fsPath}`) markAdded();
        }
      });
      return;
    }
    reply(404, {});
  });
  const peers = new WebSocketServer({ noServer: true });
  server.on("upgrade", (request, socket, head) => {
    const url = new URL(request.url ?? "", "http://localhost");
    const route = /^\/v1\/agent\/sessions\/([a-f0-9]{32})\/(view\/)?events$/.exec(url.pathname);
    if (url.searchParams.get("token") !== "test-registration" || !route) {
      socket.destroy();
      return;
    }
    const [, sessionId, view] = route;
    peers.handleUpgrade(request, socket, head, (peer) => {
      peer.send(JSON.stringify(
        view
          ? {
            type: "view.snapshot",
            page: { sessionId, epoch: "registration", revision: "0", total: 0, entries: [] },
          }
          : { type: "hello" },
      ));
    });
  });
  await new Promise<void>((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", () => {
      server.off("error", reject);
      resolve();
    });
  });
  const address = server.address();
  assert(address !== null && typeof address !== "string", "mock kernel listens on a dynamic port");
  await vscode.workspace.fs.writeFile(
    discovery,
    new TextEncoder().encode(JSON.stringify({
      version: 1,
      url: `http://127.0.0.1:${address.port}`,
      token: "test-registration",
      pid: 0,
    })),
  );
  const settings = vscode.workspace.getConfiguration("maieutics");
  const previous = settings.get<string>("discoveryFile");
  let count = 0;
  const updateFolders = async (remove: number, folders: { uri: vscode.Uri }[]) => {
    let listener: vscode.Disposable | undefined;
    let timer: ReturnType<typeof setTimeout> | undefined;
    try {
      await new Promise<void>((resolve, reject) => {
        listener = vscode.workspace.onDidChangeWorkspaceFolders(() => resolve());
        timer = setTimeout(
          () => reject(new Error("folder-change event was not delivered")),
          10_000,
        );
        if (!vscode.workspace.updateWorkspaceFolders(original.length, remove, ...folders)) {
          reject(new Error("folder change rejected"));
        }
      });
    } finally {
      listener?.dispose();
      if (timer !== undefined) clearTimeout(timer);
    }
  };
  let budget: ReturnType<typeof setTimeout> | undefined;
  try {
    await settings.update("discoveryFile", discovery.fsPath, vscode.ConfigurationTarget.Workspace);
    await updateFolders(0, [{ uri: bad }]);
    count = 1;
    // This command reaches the extension's clientOf, whose mount fails persistently.
    await vscode.commands.executeCommand("maieutics.showStatus");
    assert(statuses > 0, "project registration failure must not block the real extension command");
    assert(
      commands.includes(`%workspace open ${bad.fsPath}`),
      "the failure was exercised through clientOf",
    );
    assert(
      capabilities === 1,
      "initialization and project registration share one capabilities request",
    );
    await updateFolders(1, [{ uri: bad }, { uri: added }]);
    count = 2;
    await Promise.race([
      addedRegistered,
      new Promise<never>((_, reject) => {
        budget = setTimeout(() =>
          reject(
            new Error("the extension folder-change handler did not register the added project"),
          ), 10_000);
      }),
    ]);
    // No direct ProjectMounts calls or client retrieval caused that added-project request.
    await vscode.commands.executeCommand("maieutics.showStatus");
    assert(
      statuses >= 2,
      "a failed folder-change registration must not poison later client retrieval",
    );
    assert(
      commands.filter((text) => text === `%workspace open ${added.fsPath}`).length === 1,
      "folder-change and clientOf share successful registrations",
    );
    assert(capabilities === 1, "folder changes and retries do not re-fetch capabilities");

    const uri = vscode.Uri.from({
      scheme: "maieutics",
      path: `/sessions/${mountedSession}.maieuticsnb`,
    });
    const signal = AbortSignal.timeout(25_000);
    const probe = await openWorkbenchProbe(signal);
    const liveTabs = () =>
      vscode.window.tabGroups.all.flatMap((group) => group.tabs).filter(
        ({ input }) =>
          input instanceof vscode.TabInputWebview &&
            input.viewType.endsWith("maieutics.conversation") ||
          input instanceof vscode.TabInputCustom && input.uri.scheme === "maieutics",
      );
    const expectOpen = async (id: string, open: () => Thenable<unknown>) => {
      const mounted = Promise.withResolvers<void>();
      mounts.set(id, mounted);
      try {
        await waitForStartup(Promise.resolve(open()), signal);
        await waitForStartup(mounted.promise, signal);
        assert(liveTabs().length === 1, "the command opens exactly one live conversation");
      } finally {
        mounts.delete(id);
      }
    };
    const expectOneIn = async (column: vscode.ViewColumn, label: string) => {
      const reached = Promise.withResolvers<void>();
      const check = () => {
        const tabs = liveTabs();
        if (
          tabs.length === 1 && tabs[0].group.viewColumn === column &&
          tabs[0].group.activeTab === tabs[0]
        ) reached.resolve();
      };
      const tabs = vscode.window.tabGroups.onDidChangeTabs(check);
      const groups = vscode.window.tabGroups.onDidChangeTabGroups(check);
      try {
        check();
        await waitForStartup(reached.promise, signal);
      } catch (error) {
        throw new Error(
          `${label}: ${
            liveTabs().map((tab) => `${tab.label} in group ${tab.group.viewColumn}`).join(", ")
          }`,
          {
            cause: error,
          },
        );
      } finally {
        tabs.dispose();
        groups.dispose();
      }
    };
    const pick = async (command: string, title: string, ...args: unknown[]) => {
      const invoke = Promise.resolve(vscode.commands.executeCommand(command, ...args));
      void invoke.catch(() => {});
      await waitForQuickPick(probe, title);
      await vscode.commands.executeCommand("workbench.action.acceptSelectedQuickOpenItem");
      await waitForStartup(invoke, signal);
    };
    try {
      await expectOpen(newSession, () => vscode.commands.executeCommand("maieutics.newSession"));
      await vscode.window.tabGroups.close(liveTabs());
      await expectOpen(
        activeSession,
        () => pick("maieutics.listSessions", "Resume a stored session"),
      );
      assert(resumed.at(-1) === activeSession, "the stored-session picker resumes its selection");
      await vscode.window.tabGroups.close(liveTabs());
      await expectOpen(
        mountedSession,
        () => vscode.commands.executeCommand("maieutics.resumeSessionFromTree", mountedSession),
      );
      assert(resumed.at(-1) === mountedSession, "the Sessions tree resumes its addressed session");
      const opened = liveTabs()[0];
      await vscode.commands.executeCommand("vscode.open", uri, vscode.ViewColumn.Beside);
      await expectOneIn(
        opened.group.viewColumn,
        "a mounted split reveals the existing conversation without constructing a second view",
      );
      await vscode.window.tabGroups.close(liveTabs());
      await expectOpen(
        mountedSession,
        () => pick("maieutics.switchBranch", "Switch this conversation", activeSession),
      );
      assert(resumed.at(-1) === mountedSession, "switching branches resumes the selected lineage");
      await vscode.window.tabGroups.close(liveTabs());
      await expectOpen(mountedSession, () => vscode.commands.executeCommand("vscode.open", uri));
      const tab = liveTabs()[0];
      assert(
        tab.input instanceof vscode.TabInputCustom,
        "a mounted session opens in a custom editor",
      );
      await vscode.commands.executeCommand("maieutics.openSessionConversation", mountedSession);
      await expectOneIn(
        tab.group.viewColumn,
        "the open command reveals an already-mounted conversation",
      );
      await vscode.window.tabGroups.close(liveTabs());

      const observeReconnect = () =>
        probe.inspect(
          `new Promise(resolve => {
            const check = () => {
              const documents = [document, ...[...document.querySelectorAll("iframe")]
                .map(frame => frame.contentDocument)];
              for (const doc of documents) {
                if (doc?.querySelector("#status")?.textContent === "Connection interrupted" &&
                    doc.querySelector("[role=alert]")?.textContent?.includes("Kernel temporarily unavailable") &&
                    !doc.querySelector("#composer textarea")) {
                  resolve(true);
                  return;
                }
              }
              requestAnimationFrame(check);
            };
            check();
          })`,
          (value): value is true => value === true,
        );
      const observeConnected = () =>
        probe.inspect(
          `new Promise(resolve => {
            const check = () => {
              const documents = [document, ...[...document.querySelectorAll("iframe")]
                .map(frame => frame.contentDocument)];
              if (documents.some(doc =>
                  doc?.querySelector("#composer textarea") &&
                  !doc.querySelector("#reload") &&
                  !doc.querySelector("#context-usage") &&
                  !doc.querySelector("#session-usage") &&
                  (!doc.querySelector("#status") ||
                    doc.querySelector("#status")?.textContent === ""))) resolve(true);
              else requestAnimationFrame(check);
            };
            check();
          })`,
          (value): value is true => value === true,
        );
      for (
        const open of [
          () => vscode.commands.executeCommand("vscode.open", uri),
          () => vscode.commands.executeCommand("maieutics.openSessionConversation", mountedSession),
        ]
      ) {
        capabilitiesUnavailable = true;
        await waitForStartup(Promise.resolve(open()), signal);
        await observeReconnect();
        capabilitiesUnavailable = false;
        await expectOpen(
          mountedSession,
          () => vscode.commands.executeCommand("maieutics.reconnectConnection"),
        );
        await observeConnected();
        await vscode.window.tabGroups.close(liveTabs());
      }

      const expectActiveConversation = (sessionId: string, active: boolean) =>
        probe.inspect(
          `new Promise(resolve => {
            const target = ${JSON.stringify(sessionId)};
            const expected = ${JSON.stringify(active ? "true" : "false")};
            const check = () => {
              const documents = [document, ...[...document.querySelectorAll("iframe")]
                .map(frame => frame.contentDocument)];
              for (const doc of documents) {
                try {
                  const configuration = doc?.getElementById("configuration");
                  if (!configuration || JSON.parse(configuration.textContent).sessionId !== target) {
                    continue;
                  }
                  if (doc.querySelector("#composer textarea") &&
                      (!doc.querySelector("#status") ||
                        doc.querySelector("#status")?.textContent === "") &&
                      doc.querySelector("#app")?.dataset.conversationActive === expected) {
                    resolve(true);
                    return;
                  }
                } catch {}
              }
              requestAnimationFrame(check);
            };
            check();
          })`,
          (value): value is true => value === true,
        );
      await expectOpen(
        activeSession,
        () => vscode.commands.executeCommand("maieutics.openSessionConversation", activeSession),
      );
      await observeConnected();
      await expectActiveConversation(activeSession, true);
      const selecting = Promise.resolve(
        vscode.commands.executeCommand("maieutics.selectModel"),
      );
      void selecting.catch(() => {});
      await waitForQuickPick(probe, "Model for the next turn");
      await expectActiveConversation(activeSession, true);
      await vscode.commands.executeCommand("workbench.action.closeQuickOpen");
      await waitForStartup(selecting, signal);
      await waitForStartup(
        Promise.resolve(vscode.commands.executeCommand("maieutics.focusComposer")),
        signal,
      );
      await probe.inspect(
        `new Promise(resolve => {
          const check = () => {
            const documents = [document, ...[...document.querySelectorAll("iframe")]
              .map(frame => frame.contentDocument)];
            if (documents.some(doc => {
              const editor = doc?.querySelector("#composer textarea");
              return editor && doc.activeElement === editor;
            })) resolve(true);
            else requestAnimationFrame(check);
          };
          check();
        })`,
        (value): value is true => value === true,
      );
      await probe.inspect(
        `(() => {
          const documents = [document, ...[...document.querySelectorAll("iframe")]
            .map(frame => frame.contentDocument)];
          for (const doc of documents) {
            const editor = doc?.querySelector("#composer textarea");
            if (editor) {
              editor.value = "command draft";
              editor.dispatchEvent(new Event("input", { bubbles: true }));
              return true;
            }
          }
          return false;
        })()`,
        (value): value is true => value === true,
      );
      await waitForStartup(
        Promise.resolve(vscode.commands.executeCommand("maieutics.toggleDraftPreview")),
        signal,
      );
      await probe.inspect(
        `new Promise(resolve => {
          const check = () => {
            const documents = [document, ...[...document.querySelectorAll("iframe")]
              .map(frame => frame.contentDocument)];
            if (documents.some(doc => !!doc?.querySelector(".mui-composer-preview"))) {
              resolve(true);
            } else requestAnimationFrame(check);
          };
          check();
        })`,
        (value): value is true => value === true,
      );
      await waitForStartup(
        Promise.resolve(vscode.commands.executeCommand("maieutics.submitConversation")),
        signal,
      );
      await waitForStartup(submittedTurn.promise, signal);
      await probe.inspect(
        `new Promise(resolve => {
          const check = () => {
            const documents = [document, ...[...document.querySelectorAll("iframe")]
              .map(frame => frame.contentDocument)];
            if (documents.some(doc => doc?.querySelector("#composer textarea")?.value === "")) {
              resolve(true);
            } else requestAnimationFrame(check);
          };
          check();
        })`,
        (value): value is true => value === true,
      );
      assert(
        submittedTurns.length === 1 && submittedTurns[0] === "command draft",
        "the send command reached the active conversation once",
      );
      const waitForTabState = async (
        predicate: () => boolean,
        label: string,
        extra?: vscode.Event<unknown>,
      ) => {
        const reached = Promise.withResolvers<void>();
        const check = () => {
          if (predicate()) reached.resolve();
        };
        const tabs = vscode.window.tabGroups.onDidChangeTabs(check);
        const groups = vscode.window.tabGroups.onDidChangeTabGroups(check);
        const other = extra?.(check);
        try {
          check();
          await waitForStartup(reached.promise, signal);
        } catch (error) {
          throw new Error(
            `${label}: activeGroup=${vscode.window.tabGroups.activeTabGroup.viewColumn}, tabs=${
              liveTabs().map((tab) => `${tab.label}@${tab.group.viewColumn}`).join(", ")
            }`,
            { cause: error },
          );
        } finally {
          other?.dispose();
          tabs.dispose();
          groups.dispose();
        }
      };
      const cover = vscode.window.createWebviewPanel(
        "maieutics.active-editor-cover",
        "Active editor cover",
        vscode.ViewColumn.Beside,
        { enableScripts: false },
      );
      try {
        await expectActiveConversation(activeSession, false);
        await waitForTabState(
          () =>
            cover.active &&
            cover.viewColumn === vscode.ViewColumn.Two &&
            vscode.window.tabGroups.activeTabGroup.viewColumn === vscode.ViewColumn.Two,
          "the split cover panel did not become active in group 2",
          cover.onDidChangeViewState,
        );
        await waitForStartup(
          Promise.resolve(
            vscode.commands.executeCommand("maieutics.openSessionConversation", splitSession),
          ),
          signal,
        );
        await expectActiveConversation(splitSession, true);
        await waitForTabState(
          () =>
            new Set(liveTabs().map((tab) => tab.group.viewColumn)).size === 2 &&
            vscode.window.tabGroups.activeTabGroup.viewColumn === vscode.ViewColumn.Two,
          "the split conversation did not open in group 2 alongside the active conversation",
        );
        cover.dispose();
        await waitForTabState(
          () =>
            !vscode.window.tabGroups.all.some((group) =>
              group.tabs.some((tab) => tab.label === "Active editor cover")
            ) &&
            new Set(liveTabs().map((tab) => tab.group.viewColumn)).size === 2 &&
            vscode.window.tabGroups.activeTabGroup.viewColumn === vscode.ViewColumn.Two,
          "disposing the split cover did not leave both conversations open with group 2 active",
        );
        const selecting = Promise.resolve(
          vscode.commands.executeCommand("maieutics.selectModel"),
        );
        void selecting.catch(() => {});
        await waitForQuickPick(probe, "Model for the next turn");
        await vscode.commands.executeCommand("workbench.action.focusFirstEditorGroup");
        await waitForQuickPickClosed(probe, "Model for the next turn");
        await waitForStartup(selecting, signal);
        await expectActiveConversation(activeSession, true);
        await expectActiveConversation(splitSession, false);
        const preference = vscode.workspace.getConfiguration("maieutics");
        await preference.update(
          "conversation.dimInactiveEditors",
          false,
          vscode.ConfigurationTarget.Workspace,
        );
        await probe.inspect(
          `new Promise(resolve => {
            const check = () => {
              const documents = [document, ...[...document.querySelectorAll("iframe")]
                .map(frame => frame.contentDocument)];
              for (const doc of documents) {
                try {
                  const configuration = doc?.getElementById("configuration");
                  if (!configuration ||
                      JSON.parse(configuration.textContent).sessionId !== ${
            JSON.stringify(activeSession)
          }) {
                    continue;
                  }
                  if (doc.querySelector("#app")?.dataset.dimInactive === "false") resolve(true);
                } catch {}
              }
              requestAnimationFrame(check);
            };
            check();
          })`,
          (value): value is true => value === true,
        );
        await preference.update(
          "conversation.dimInactiveEditors",
          true,
          vscode.ConfigurationTarget.Workspace,
        );
        holdProfile = true;
        const selectingConfirmed = Promise.resolve(
          vscode.commands.executeCommand("maieutics.selectModel"),
        );
        void selectingConfirmed.catch(() => {});
        await waitForQuickPick(probe, "Model for the next turn");
        await vscode.commands.executeCommand("workbench.action.acceptSelectedQuickOpenItem");
        await waitForStartup(profileRequested.promise, signal);
        await vscode.commands.executeCommand("workbench.action.focusSecondEditorGroup");
        await expectActiveConversation(activeSession, false);
        profileGate.resolve();
        await waitForStartup(profileDone.promise, signal);
        assert(
          !profileAborted,
          "a confirmed profile write was cancelled when its editor lost focus",
        );
        await waitForStartup(profileObserved.promise, signal);
        await waitForStartup(selectingConfirmed, signal);
      } finally {
        cover.dispose();
      }
      await vscode.window.tabGroups.close(liveTabs());

      conversationSupported = false;
      await waitForStartup(
        Promise.resolve(vscode.commands.executeCommand("maieutics.restartServer")),
        signal,
      );
      await vscode.commands.executeCommand("vscode.open", uri);
      await probe.inspect(
        `new Promise(resolve => {
        const check = () => {
          const documents = [document, ...[...document.querySelectorAll("iframe")]
            .map(frame => frame.contentDocument)];
          if (documents.some(doc => doc?.querySelector("[role=alert]")?.textContent
            ?.includes("Update the Maieutics executable"))) {
            resolve(true);
          } else {
            requestAnimationFrame(check);
          }
        };
        check();
      })`,
        (value): value is true => value === true,
      );
    } finally {
      probe.dispose();
      await vscode.window.tabGroups.close(liveTabs());
    }
  } finally {
    if (budget !== undefined) clearTimeout(budget);
    try {
      if (count) await updateFolders(count, []);
      await settings.update("discoveryFile", previous, vscode.ConfigurationTarget.Workspace);
      // Reset the actual extension connection. The test host's executable path is deliberately invalid.
      await vscode.commands.executeCommand("maieutics.restartServer").then(
        () => {
          throw new Error("the isolated host unexpectedly launched a real kernel");
        },
        () => {},
      );
    } finally {
      for (const peer of peers.clients) peer.terminate();
      peers.close();
      server.closeAllConnections();
      await new Promise<void>((resolve, reject) =>
        server.close((error) => error ? reject(error) : resolve())
      );
    }
  }
}

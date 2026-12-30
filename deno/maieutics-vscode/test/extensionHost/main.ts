/**
 * Extension-host test entry for the real-VSCode extension tests. Bundled by
 * `deno task build:test` into a zero-dependency CJS module
 * (`dist/test/extensionHost.cjs`) that a real VS Code loads through
 * `--extensionTestsPath` and invokes as `exports.run()`; a rejected run makes
 * VS Code exit non-zero. The tests drive the real extension in the same host a user session
 * runs in: extension activation, conversation and snapshot editors,
 * and the IDE executor (ADR 0042 stage A) against the built-in
 * TypeScript language service.
 *
 * The final verdict records the first error and failed test names for diagnostics.
 */

import * as vscode from "vscode";
import { env } from "node:process";
import { waitForStartup } from "../../startupWait.ts";
import { executeIdeMethod } from "../../ideExecution.ts";
import { ConversationPanel } from "../../conversationPanels.ts";
import {
  testBackgroundConversationInput,
  testHistoricalConversationReplay,
  testProcessApprovalCancellation,
  testQuickInputCoordination,
} from "./conversationInput.ts";
import { FrontendClient } from "../../client.ts";
import { MaieuticsFileSystemProvider } from "../../vfs.ts";
import { emptyNotebook, parseNotebook } from "../../../maieutics-frontend/notebookFormat.ts";
import { testSnapshotEditorAsync } from "./snapshot.ts";
import { FrontendError } from "../../protocol.ts";
import { testProjectRegistrationAsync } from "./projectRegistration.ts";
import { testDocumentEditing } from "./documentEditing.ts";
import { testWorkspaceSaving } from "./workspaceSaving.ts";
import { testConversationRenderingAsync } from "./conversationRendering.ts";
import { testConversationPanelAsync } from "./conversation.ts";
import {
  testInputResolvedAndQuickPickEmptyEnter,
  testNativeImageSubmission,
  testPendingFormCancellation,
  testPendingFormProgressSharedAcrossPauseAndResume,
} from "./interactionRegressions.ts";
import { testHiddenConversationIdeAsync } from "./conversationIde.ts";

/** Upper bound on waiting for the built-in TypeScript extension: it
 * activates lazily on first use and starts (or warms) a TS server process,
 * so the first seconds of a fresh window legitimately produce no hover. */
const HoverTimeoutMs = 60_000;
const HoverPollIntervalMs = 1_000;

/** The extension id from package.json (publisher + name). */
const ExtensionId = "ghostflyby.maieutics-vscode";

interface HostTest {
  name: string;
  run: () => Promise<void> | void;
}

function assert(condition: unknown, label: string): asserts condition {
  if (!condition) throw new Error(`assertion failed: ${label}`);
}

function delay(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

/** The first workspace folder: the runner opens a scratch directory as the
 * only folder, so test fixtures land there and nowhere else. */
function workspaceRoot(): vscode.Uri {
  const folders = vscode.workspace.workspaceFolders;
  assert(folders !== undefined && folders.length > 0, "a workspace folder is open");
  return folders[0].uri;
}

/** The extension is installed in the host's registry and activates. */
async function testActivationAsync(): Promise<void> {
  assert(
    vscode.workspace.getConfiguration("chat").get("disableAIFeatures") === true,
    "isolated user settings disable built-in Chat before editor tests",
  );
  // The host suite supplies controlled protocol peers. Incidental completion calls
  // must never launch a real kernel against the developer's persistent home.
  await vscode.workspace.getConfiguration("maieutics").update(
    "executablePath",
    vscode.Uri.joinPath(workspaceRoot(), "not-a-real-kernel").fsPath,
    vscode.ConfigurationTarget.Workspace,
  );
  const extension = vscode.extensions.getExtension(ExtensionId);
  assert(extension !== undefined, "the maieutics-vscode extension is installed");
  if (!extension.isActive) await extension.activate();
  assert(extension.isActive, "the extension reports isActive after activate()");
}

/** VS Code stats a session notebook before its first read. Empty sessions are live
 * but absent from the stored-session listing, so stat must consult the session itself. */
async function testFreshSessionVfsAsync(): Promise<void> {
  const sessionId = "e".repeat(32);
  let fetched = 0;
  const provider = new MaieuticsFileSystemProvider({
    listSessions: () => Promise.resolve([]),
    fetchTranscript: (id) => {
      assert(id === sessionId, "stat resolves the addressed session");
      fetched++;
      const notebook = emptyNotebook();
      notebook.session = { serverSessionId: id };
      return Promise.resolve(notebook);
    },
    currentWorkspace: () => ({ caseInsensitive: false }),
  });
  const registration = vscode.workspace.registerFileSystemProvider(
    "maieutics-session-test",
    provider,
  );
  try {
    await provider.refresh();
    const uri = vscode.Uri.from({
      scheme: "maieutics-session-test",
      path: `/sessions/${sessionId}.maieuticsnb`,
    });
    const stat = await vscode.workspace.fs.stat(uri);
    assert(stat.type === vscode.FileType.File, "a fresh zero-turn session exists before readFile");
    const snapshot = parseNotebook(await vscode.workspace.fs.readFile(uri));
    assert(
      snapshot.session?.serverSessionId === sessionId,
      "the materialized snapshot keeps the fresh session id",
    );
    assert(fetched === 1, "stat and snapshot read share the materialized transcript");
    provider.syncSessions([]);
    assert(
      (await vscode.workspace.fs.stat(uri)).type === vscode.FileType.File,
      "a stored-list refresh cannot hide a live view",
    );
  } finally {
    registration.dispose();
  }
}

/** An unreachable server must not be presented as a nonexistent notebook. */
async function testVfsLookupFailureAsync(): Promise<void> {
  for (
    const [status, code, expected] of [
      [404, "not_found", "FileNotFound"],
      [503, "unavailable", "Unavailable"],
    ] as const
  ) {
    const provider = new MaieuticsFileSystemProvider({
      listSessions: () => Promise.resolve([]),
      fetchTranscript: () => Promise.reject(new FrontendError(code, status, "Lookup failed")),
      currentWorkspace: () => ({ caseInsensitive: false }),
    });
    const uri = vscode.Uri.from({
      scheme: "maieutics",
      path: `/sessions/${"f".repeat(32)}.maieuticsnb`,
    });
    let observed: unknown;
    try {
      await provider.stat(uri);
    } catch (error) {
      observed = error;
    }
    assert(
      observed instanceof vscode.FileSystemError && observed.code === expected,
      `VFS preserves the difference between missing and unavailable sessions (${status})`,
    );
  }
}

async function testStandaloneIdeRequestsAsync(): Promise<void> {
  const sessionId = "d".repeat(32);
  const file = vscode.Uri.joinPath(workspaceRoot(), "ide-bridge-fixture.txt");
  const privateText = "private-ide-content";
  await vscode.workspace.fs.writeFile(file, new TextEncoder().encode(privateText));
  const requests = [
    { requestId: "ide-roots", method: "maieutics/fs/list", params: {} },
    {
      requestId: "ide-list",
      method: "maieutics/fs/local/list",
      params: { uri: workspaceRoot().toString(), maximumEntries: 100 },
    },
    { requestId: "ide-read", method: "maieutics/fs/local/read", params: { uri: file.toString() } },
    {
      requestId: "ide-missing",
      method: "maieutics/fs/local/read",
      params: { uri: vscode.Uri.joinPath(workspaceRoot(), "absent-ide-file").toString() },
    },
    { requestId: "ide-unsupported", method: "workspace/executeCommand", params: {} },
  ];
  const answers = new Map<string, { value?: unknown; error?: { code: string; message: string } }>();
  const dispatched = new Set<string>();
  const dispatchedBeforeNextFrame: boolean[] = [];
  let releaseRoots = () => {};
  const rootsReleased = new Promise<void>((resolve) => releaseRoots = resolve);
  let completed = () => {};
  const allAnswersLogged = new Promise<void>((resolve) => completed = resolve);
  const loggedAnswers = new Set<string>();
  let startStall = () => {};
  const stallAllowed = new Promise<void>((resolve) => startStall = resolve);
  let submittedStall = () => {};
  const stallSubmitted = new Promise<void>((resolve) => submittedStall = resolve);
  let stalledSignal: AbortSignal | undefined;
  let reached = () => {};
  const allRequestsConsumed = new Promise<void>((resolve) => reached = resolve);
  const client = FrontendClient.fromDiscovery({
    version: 1,
    url: "http://127.0.0.1:9",
    token: "test",
    pid: 0,
  });
  const respond = client.ideRequests.respond.bind(client.ideRequests);
  client.ideRequests.respond = (request, host, signal) => {
    dispatched.add(request.requestId);
    return respond(request, host, signal);
  };
  client.capabilities = () =>
    Promise.resolve({
      protocolVersion: 1,
      serverVersion: "test",
      multiSession: true,
      conversationView: { version: 1 },
      session: { id: sessionId, turns: 0, persistenceEnabled: true },
    });
  client.sessionInfo = () => Promise.resolve({ id: sessionId, turns: 0, persistenceEnabled: true });
  client.conversationEvents = async function* (_id, signal) {
    yield {
      type: "view.snapshot",
      page: { sessionId, epoch: "test", revision: "0", total: 0, entries: [] },
    };
    if (signal && !signal.aborted) {
      await new Promise<void>((resolve) =>
        signal.addEventListener("abort", () => resolve(), { once: true })
      );
    }
  };
  client.submitIdeAnswer = async (id, answer, signal) => {
    if (id === "ide-stalled") {
      stalledSignal = signal;
      submittedStall();
      return await new Promise<boolean>(() => {});
    }
    answers.set(id, answer);
    if (id === "ide-roots") await rootsReleased;
    return true;
  };
  client.events = async function* (_sessionId, options = {}) {
    assert(options.runId === undefined, "the bridge uses the session stream without an Agent run");
    yield { type: "hello" };
    for (const request of requests) {
      yield { type: "ide.request", data: request };
      dispatchedBeforeNextFrame.push(dispatched.has(request.requestId));
    }
    reached();
    await stallAllowed;
    if (options.signal?.aborted) return;
    yield {
      type: "ide.request",
      data: { requestId: "ide-stalled", method: "maieutics/fs/list", params: {} },
    };
    if (options.signal?.aborted) return;
    await new Promise<void>((resolve) =>
      options.signal?.addEventListener("abort", () => resolve(), { once: true })
    );
  };
  const output = vscode.window.createOutputChannel("standalone-ide-test");
  const logs: string[] = [];
  const append = output.appendLine.bind(output);
  output.appendLine = (message) => {
    logs.push(message);
    append(message);
    for (const request of requests) {
      if (message.includes(request.requestId) && message.includes("answered")) {
        loggedAnswers.add(request.requestId);
      }
    }
    if (loggedAnswers.size === requests.length) completed();
  };
  const panel = vscode.window.createWebviewPanel(
    "maieutics.ide-test",
    "IDE Test",
    vscode.ViewColumn.Active,
  );
  const closing: Promise<void>[] = [];
  const extension = vscode.extensions.getExtension(ExtensionId);
  assert(extension, "extension is available");
  new ConversationPanel(
    panel,
    extension.extensionUri,
    sessionId,
    () => Promise.resolve(client),
    (message) => output.appendLine(message),
    (task) => closing.push(task),
  );
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    await Promise.race([
      (async () => {
        await allRequestsConsumed;
        assert(
          dispatchedBeforeNextFrame.every(Boolean),
          "each standalone IDE request is dispatched before its strict successor",
        );
        releaseRoots();
        await allAnswersLogged;
        startStall();
        await stallSubmitted;
        panel.dispose();
        await Promise.all(closing);
        assert(
          stalledSignal !== undefined && !stalledSignal.aborted,
          "stream disposal detaches its wait without cancelling the connection-owned submission",
        );
        await client.ideRequests.dispose();
        assert(
          logs.some((line) => line.includes("ide-stalled") && line.includes("cancelled")),
          "connection disposal cancels and joins a stalled IDE submission",
        );
      })(),
      new Promise<never>((_, reject) => {
        timer = setTimeout(
          () => reject(new Error("The IDE request stream did not advance.")),
          20_000,
        );
      }),
    ]);
    const roots = answers.get("ide-roots")?.value as { folders?: unknown[] } | undefined;
    assert((roots?.folders?.length ?? 0) > 0, "the roots query uses the actual editor workspace");
    const listing = answers.get("ide-list")?.value as { entries?: { name: string }[] } | undefined;
    assert(
      listing?.entries?.some((entry) => entry.name === "ide-bridge-fixture.txt"),
      "the directory is listed through workspace.fs",
    );
    assert(
      (answers.get("ide-read")?.value as { content?: string })?.content === privateText,
      "the read returns the file content",
    );
    assert(
      answers.get("ide-missing")?.error?.code === "fs_not_found",
      "filesystem failures retain their typed code",
    );
    assert(
      answers.get("ide-unsupported")?.error?.code === "ide_method_unsupported",
      "arbitrary editor commands remain rejected",
    );
    assert(
      logs.some((line) => line.includes("ide-roots") && line.includes("received")),
      "request reception is logged with its identity",
    );
    assert(
      logs.some((line) => line.includes("ide-read") && line.includes("answered")),
      "the answer is logged with its identity",
    );
    assert(
      logs.every((line) => !line.includes(privateText) && !line.includes(file.toString())),
      "IDE logs omit arguments and results",
    );
  } finally {
    if (timer !== undefined) clearTimeout(timer);
    releaseRoots();
    startStall();
    panel.dispose();
    await Promise.all(closing);
    await client.ideRequests.dispose();
    output.dispose();
  }
}

/** The IDE executor dispatches into the real language services: hover over
 * `answer` comes from the built-in TypeScript extension, and Problems
 * carries the file's diagnostics once the TS server analyzed it. */
async function testIdeExecutorAsync(): Promise<void> {
  const sampleUri = vscode.Uri.joinPath(workspaceRoot(), "sample.ts");
  // Line 2 plants a deterministic type error (number into string) so the
  // Problems assertions have a real diagnostic to find: a perfectly clean
  // file may carry no diagnostics entry at all, which would make "documents
  // contains the file" unfalsifiable.
  const source = "const answer: number = 42;\nexport const mismatch: string = answer;\n";
  await vscode.workspace.fs.writeFile(sampleUri, new TextEncoder().encode(source));
  await vscode.window.showTextDocument(await vscode.workspace.openTextDocument(sampleUri));

  // Position of `answer`'s identifier on line 0 (LSP 0-based).
  const position = { line: 0, character: 8 };
  let hover: unknown;
  let waitedMs = 0;
  while (waitedMs < HoverTimeoutMs) {
    const attempt = await executeIdeMethod("textDocument/hover", {
      uri: sampleUri.toString(),
      position,
    });
    if (hoverArrived(attempt)) {
      hover = attempt;
      break;
    }
    await delay(HoverPollIntervalMs);
    waitedMs += HoverPollIntervalMs;
  }
  if (hover === undefined) {
    throw new Error(
      `textDocument/hover produced no hover within ${HoverTimeoutMs}ms.\n` +
        `installed extensions: ${describeExtensions()}\n` +
        `current problems: ${describeProblems()}`,
    );
  }

  // executeIdeMethod normalizes hover contents to MarkupContent (ADR 0042
  // decision 4): kind is a fixed tag, value the provider's rendered text.
  const first = hoverPayloadOf(hover);
  assert(first !== undefined, "the hover result carries a hover payload");
  const contents = first.contents as { kind?: unknown; value?: unknown } | undefined;
  assert(contents !== undefined, "the hover carries contents");
  assert(
    contents.kind === "markdown" || contents.kind === "plaintext",
    `contents.kind is a MarkupContent kind (got ${String(contents.kind)})`,
  );
  assert(
    typeof contents.value === "string" && contents.value.length > 0,
    "contents.value is a non-empty string",
  );

  // The TS server publishes diagnostics asynchronously after answering
  // hovers — on a cold CI runner that lag is seconds — so poll the problems
  // answer until the planted error shows up (bounded), then assert on its
  // content: the file must arrive with at least one real diagnostic.
  let problems:
    | { documents: { uri: string; diagnostics: unknown[] }[]; analyzedDocuments: number }
    | undefined;
  let waitedForProblemsMs = 0;
  while (waitedForProblemsMs < HoverTimeoutMs) {
    const attempt = await executeIdeMethod("maieutics/problems", {}) as {
      documents: { uri: string; diagnostics: unknown[] }[];
      analyzedDocuments: number;
    };
    const entry = attempt.documents.find((candidate) => candidate.uri === sampleUri.toString());
    if (entry !== undefined && entry.diagnostics.length > 0) {
      problems = attempt;
      break;
    }
    await delay(HoverPollIntervalMs);
    waitedForProblemsMs += HoverPollIntervalMs;
  }
  if (problems === undefined) {
    throw new Error(
      `maieutics/problems never carried ${sampleUri.toString()} with diagnostics within ${HoverTimeoutMs}ms.\n` +
        `current problems: ${describeProblems()}`,
    );
  }
  assert(
    problems.documents.some((entry) => entry.uri === sampleUri.toString()),
    `problems documents contain ${sampleUri.toString()}`,
  );
  assert(
    (problems.documents.find((entry) => entry.uri === sampleUri.toString())?.diagnostics.length ??
      0) >= 1,
    "the planted type error arrives as a real diagnostic",
  );
  assert(
    problems.analyzedDocuments >= 1,
    `problems reports at least one analyzed document (got ${problems.analyzedDocuments})`,
  );
}

/** A poll result counts once a hover payload exists: the VS Code provider
 * command answers Hover[], while the executor's documented normalized shape
 * is a single {contents, range} object — either envelope carries the
 * contents contract the assertions below check. */
function hoverArrived(result: unknown): boolean {
  if (Array.isArray(result)) return result.length > 0;
  return typeof result === "object" && result !== null && "contents" in result;
}

/** The hover payload of a result in either envelope. */
function hoverPayloadOf(result: unknown): { contents?: unknown } | undefined {
  return Array.isArray(result) ? result[0] as { contents?: unknown } | undefined : result as {
    contents?: unknown;
  };
}

/** Timeout diagnostics: which extensions the host actually loaded, so a
 * missing built-in TypeScript service is visible in the failure. */
function describeExtensions(): string {
  return vscode.extensions.all
    .map((extension) => `${extension.id}${extension.isActive ? "" : " (inactive)"}`)
    .join(", ");
}

/** Timeout diagnostics: the editor's current diagnostics map, so a TS server
 * that never analyzed the sample is visible in the failure. */
function describeProblems(): string {
  const entries = vscode.languages.getDiagnostics() as [
    uri: { toString(): string },
    diagnostics: unknown,
  ][];
  if (entries.length === 0) return "(no document has diagnostics yet)";
  return entries
    .map(([uri, diagnostics]) =>
      `${uri.toString()}: ${Array.isArray(diagnostics) ? diagnostics.length : 0} diagnostic(s)`
    )
    .join("; ");
}

const tests: HostTest[] = [
  {
    name: "native images retain media types and percent-prefixed prose stays structured and queued",
    run: testNativeImageSubmission,
  },
  {
    name: "pending native form fields explain hiding and offer explicit cancellation",
    run: testPendingFormCancellation,
  },
  {
    name: "input.resolved retires unscoped approvals and empty QuickPick Enter does not cancel",
    run: testInputResolvedAndQuickPickEmptyEnter,
  },
  {
    name: "paused multi-field native form preserves entered values in pending input popover",
    run: testPendingFormProgressSharedAcrossPauseAndResume,
  },
  { name: "extension is installed and activates", run: testActivationAsync },
  {
    name: "saved snapshots open in the conversation editor and follow the VS Code display language",
    run: () => testSnapshotEditorAsync(workspaceRoot()),
  },
  {
    name: "the extension reconnects offline conversation tabs and registers folder changes",
    run: () => testProjectRegistrationAsync(workspaceRoot()),
  },
  { name: "a fresh session snapshot survives stat before read", run: testFreshSessionVfsAsync },
  {
    name: "VFS distinguishes missing sessions from unavailable servers",
    run: testVfsLookupFailureAsync,
  },
  { name: "the IDE executor reaches the real language services", run: testIdeExecutorAsync },
  {
    name: "save all persists dirty text and notebooks across IDE projects",
    run: testWorkspaceSaving,
  },
  {
    name: "IDE edits use versioned documents, undo, and unsaved TypeScript buffers",
    run: testDocumentEditing,
  },
  {
    name: "standalone IDE requests answer outside an Agent run",
    run: testStandaloneIdeRequestsAsync,
  },
  {
    name:
      "conversation panel pages history, preserves drafts and follows the VS Code display language",
    run: testConversationPanelAsync,
  },
  {
    name: "conversation webview bridges SSR and live form actions",
    run: testConversationRenderingAsync,
  },
  {
    name: "an approval can be answered after hiding and closing its conversation",
    run: testBackgroundConversationInput,
  },
  {
    name:
      "native input prioritizes pending requests and preserves interrupted forms without implicit answers",
    run: testQuickInputCoordination,
  },
  {
    name: "settled replay neither marks hidden conversations busy nor sends notifications",
    run: testHistoricalConversationReplay,
  },
  {
    name: "a live terminal dismisses process approval without sending an answer",
    run: testProcessApprovalCancellation,
  },
  {
    name: "hidden conversation views retain one connection-owned IDE answer",
    run: testHiddenConversationIdeAsync,
  },
];

/** VS Code exits through its test lifecycle when this function returns or rejects. */
export async function run(): Promise<void> {
  const failed: string[] = [];
  let firstError: string | null = null;
  const timeoutMs = Number(env.MAIEUTICS_VSCODE_TIMEOUT_MS ?? "600000");
  const budget = AbortSignal.timeout(timeoutMs);
  try {
    const filter = vscode.workspace.getConfiguration("maieutics").get<string>("testFilter");
    const selected = tests.filter((test) => filter === undefined || test.name.includes(filter));
    if (!selected.length) throw new Error(`No extension-host tests match ${filter}`);
    for (const test of selected) {
      console.log("  START -", test.name);
      try {
        budget.throwIfAborted();
        await waitForStartup(Promise.resolve(test.run()), budget);
        console.log("  ok -", test.name);
      } catch (error) {
        failed.push(test.name);
        const message = error instanceof Error ? (error.stack ?? error.message) : String(error);
        firstError ??= `${test.name}: ${message}`;
        console.log("  FAIL -", test.name);
        console.log(message);
        if (budget.aborted) {
          throw new Error(`Extension-host tests exceeded ${timeoutMs}ms during ${test.name}`, {
            cause: error,
          });
        }
      }
    }
    if (failed.length > 0) {
      throw new Error(
        `${failed.length} of ${tests.length} extension-host tests failed (${failed.join("; ")})`,
      );
    }
  } catch (error) {
    firstError ??= error instanceof Error ? error.message : String(error);
    throw error;
  } finally {
    await writeSentinelAsync({
      ok: firstError === null && failed.length === 0,
      error: firstError,
      failed,
    });
  }
}

/** Preserve named failures alongside the editor's exit code and logs. */
async function writeSentinelAsync(verdict: {
  ok: boolean;
  error: string | null;
  failed: string[];
}): Promise<void> {
  try {
    await vscode.workspace.fs.writeFile(
      vscode.Uri.joinPath(workspaceRoot(), "sentinel.json"),
      new TextEncoder().encode(JSON.stringify(verdict)),
    );
  } catch (error) {
    console.error("FAILED TO WRITE SENTINEL:", error);
  }
}

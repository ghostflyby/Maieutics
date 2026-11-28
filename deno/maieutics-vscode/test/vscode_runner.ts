/// <reference lib="deno.ns" />
/**
 * Real-VSCode extension test runner. Resolves a VS Code install — env
 * override (MAIEUTICS_VSCODE_PATH, normalized to the .app bundle), then
 * `realpath(which code)` walked up to its bundle, then the platform default
 * install, then a download through `@vscode/test-electron` (the CI shape) —
 * launches it against the bundled `dist/test/extensionHost.cjs` entry with
 * isolated user-data/extensions directories and a scratch workspace folder,
 * and reads the verdict from the sentinel file the test entry writes into
 * that folder. `deno task test:vscode` wires the builds and this runner
 * together.
 *
 * Launch contract, pinned empirically on this machine and not to be
 * substituted:
 * - macOS launches through `open -n -g -j <App.app> --args <flags>
 *   <workspace>`. Starting the Electron binary directly pops a window that
 *   steals focus, and the `code` CLI wrapper is only supported while no other
 *   instance runs and detaches anyway (it exits 0 after ~1s without waiting
 *   or carrying the child's exit code). `-n` forces a separate instance so
 *   the arguments are not folded into an editor the user already has open,
 *   `-g` leaves the foreground alone, `-j` hides the window — the extension
 *   activates and the sentinel lands even in the hidden instance. `open`
 *   cannot carry the child's exit code, so the verdict is the
 *   `<workspace>/sentinel.json` the entry writes in its finally block
 *   (test/extensionHost/main.ts). Native stdout/stderr redirection retains
 *   the detached editor's test output and startup errors.
 * - Linux (CI) starts the binary directly, wrapped in an external
 *   `xvfb-run -a` when one is installed — the exit code is reliable there;
 *   the sentinel is still the primary verdict and doubles as diagnostics.
 *   Windows starts the binary directly.
 * - After the verdict (timeout included), `pkill -f <user-data-dir>` reaps
 *   exactly this run's instance — the pattern is the run's unique scratch
 *   path, so a user's own VS Code is never touched.
 */

import { basename, dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

/** The entry's verdict file, polled where the runner created the workspace. */
const SentinelFileName = "sentinel.json";

/** The runner polls the sentinel at this cadence. */
const PollIntervalMs = 1_000;

/** Platform-default VS Code installs, probed before download mode; any other
 * platform goes straight to download. */
const PlatformDefaults: Partial<Record<string, string>> = {
  darwin: "/Applications/Visual Studio Code.app",
  linux: "/usr/share/code/code",
};

interface ResolvedInstall {
  /** macOS: the .app bundle handed to `open`; elsewhere: the Electron binary. */
  target: string;
  source: string;
}

/** The sentinel's shape — only what the runner reads; the entry may carry
 * extra fields, unknown ones are ignored. */
interface Sentinel {
  ok: boolean;
  error?: string | null;
  failed?: string[];
}

type Verdict = { ok: true } | { ok: false; reason: string };

async function isFileAsync(path: string): Promise<boolean> {
  try {
    return (await Deno.stat(path)).isFile;
  } catch {
    return false;
  }
}

/** The workspace-save tests use an independent file-backed Notebook provider. */
async function createNotebookFixture(scratch: string): Promise<string> {
  const root = join(scratch, "notebook-fixture");
  await Deno.mkdir(root);
  await Deno.writeTextFile(
    join(root, "package.json"),
    JSON.stringify({
      name: "maieutics-notebook-test-fixture",
      version: "1.0.0",
      publisher: "ghostflyby",
      engines: { vscode: "^1.101.0" },
      main: "./extension.cjs",
      contributes: {
        notebooks: [{
          type: "maieutics-test-notebook",
          displayName: "Notebook Save Fixture",
          selector: [{ filenamePattern: "*.maieutics-test-nb" }],
        }],
      },
    }),
  );
  await Deno.writeTextFile(
    join(root, "extension.cjs"),
    `
    const vscode = require("vscode");
    exports.activate = context => {
      context.subscriptions.push(vscode.workspace.registerNotebookSerializer(
        "maieutics-test-notebook",
        {
          deserializeNotebook: bytes => new vscode.NotebookData(
            JSON.parse(new TextDecoder().decode(bytes)).map(
              value => new vscode.NotebookCellData(vscode.NotebookCellKind.Code, value, "markdown")
            )
          ),
          serializeNotebook: notebook => new TextEncoder().encode(
            JSON.stringify(notebook.cells.map(cell => cell.value))
          )
        }
      ));
    };
  `,
  );
  return root;
}

async function isDirectoryAsync(path: string): Promise<boolean> {
  try {
    return (await Deno.stat(path)).isDirectory;
  } catch {
    return false;
  }
}

async function realPathOrNullAsync(path: string): Promise<string | undefined> {
  try {
    return await Deno.realPath(path);
  } catch {
    return undefined;
  }
}

/** The `which`/`where` locator for one name: the first hit's path, or
 * undefined when the locator is missing or finds nothing. */
async function whichAsync(name: string): Promise<string | undefined> {
  const [locator, ...flags] = Deno.build.os === "windows" ? ["where", name] : ["which", name];
  try {
    const output = await new Deno.Command(locator, {
      args: flags,
      stdin: "null",
      stdout: "piped",
      stderr: "null",
    }).output();
    if (!output.success) return undefined;
    const first = new TextDecoder().decode(output.stdout).split("\n")[0]?.trim();
    return first !== undefined && first.length > 0 ? first : undefined;
  } catch {
    return undefined;
  }
}

/** Walks up from `path` (symlinks resolved) to the nearest enclosing `.app`
 * bundle directory; undefined when no ancestor is one. */
async function enclosingAppAsync(path: string): Promise<string | undefined> {
  let current = await realPathOrNullAsync(path);
  if (current === undefined) return undefined;
  for (;;) {
    if (current.endsWith(".app") && await isDirectoryAsync(current)) return current;
    const parent = dirname(current);
    if (parent === current) return undefined;
    current = parent;
  }
}

/** Linux `code` hits are CLI wrappers (`<root>/bin/code`); the Electron
 * binary they shell out to sits at `<root>/code`. Launching the wrapper
 * itself would detach from the child's exit code — the same failure the
 * macOS contract rules out — so resolve past it. */
async function linuxBinaryBehindCliAsync(cli: string): Promise<string | undefined> {
  const resolved = await realPathOrNullAsync(cli);
  if (resolved === undefined) return undefined;
  const binDir = dirname(resolved);
  if (basename(binDir) !== "bin") return undefined;
  const binary = join(dirname(binDir), basename(resolved));
  return await isFileAsync(binary) ? binary : undefined;
}

async function resolveInstallAsync(): Promise<ResolvedInstall> {
  const override = Deno.env.get("MAIEUTICS_VSCODE_PATH");
  if (override !== undefined) {
    if (Deno.build.os === "darwin") {
      // The override may name the .app or anything inside it; normalize up to
      // the bundle, which is what `open` launches.
      const app = await enclosingAppAsync(override);
      if (app === undefined) {
        throw new Error(
          `MAIEUTICS_VSCODE_PATH is set but is neither a .app bundle nor inside one: ${override}`,
        );
      }
      return { target: app, source: "MAIEUTICS_VSCODE_PATH" };
    }
    if (!await isFileAsync(override)) {
      throw new Error(`MAIEUTICS_VSCODE_PATH is set but does not point to a file: ${override}`);
    }
    return { target: override, source: "MAIEUTICS_VSCODE_PATH" };
  }

  const cli = await whichAsync("code");
  if (Deno.build.os === "darwin" && cli !== undefined) {
    const app = await enclosingAppAsync(cli);
    if (app !== undefined) return { target: app, source: "realpath(which code)" };
  }
  if (Deno.build.os === "linux" && cli !== undefined) {
    const binary = await linuxBinaryBehindCliAsync(cli);
    if (binary !== undefined) return { target: binary, source: "realpath(which code) beside bin/" };
  }

  const platformDefault = PlatformDefaults[Deno.build.os];
  if (platformDefault !== undefined) {
    const exists = Deno.build.os === "darwin"
      ? await isDirectoryAsync(platformDefault)
      : await isFileAsync(platformDefault);
    if (exists) return { target: platformDefault, source: `platform default (${Deno.build.os})` };
  }

  const version = Deno.env.get("MAIEUTICS_VSCODE_VERSION") ?? "stable";
  console.log(`no local VS Code found — downloading ${version} via @vscode/test-electron…`);
  const { downloadAndUnzipVSCode } = await import("@vscode/test-electron");
  const executablePath = await downloadAndUnzipVSCode(version);
  if (Deno.build.os === "darwin") {
    // The download unzips a .app bundle; `open` needs the bundle, not the
    // Electron binary inside it.
    const app = await enclosingAppAsync(executablePath);
    if (app !== undefined) {
      return { target: app, source: `downloaded via @vscode/test-electron (${version})` };
    }
  }
  return { target: executablePath, source: `downloaded via @vscode/test-electron (${version})` };
}

/** VS Code binds a unix IPC socket under the user-data dir; macOS's long
 * per-process TMPDIR pushes that path past the 103-character sun_path limit
 * (the host then dies with `listen EINVAL`), so the scratch tree lives
 * directly under /tmp where the full socket path stays short. */
async function makeScratchDirAsync(): Promise<string> {
  let scratch: string;
  if (Deno.build.os !== "windows") {
    try {
      if ((await Deno.stat("/tmp")).isDirectory) {
        scratch = await Deno.makeTempDir({ dir: "/tmp", prefix: "maieutics-vscode-test-" });
      } else {
        scratch = await Deno.makeTempDir({ prefix: "maieutics-vscode-test-" });
      }
    } catch {
      // No /tmp (unusual) — fall through to the default temp dir.
      scratch = await Deno.makeTempDir({ prefix: "maieutics-vscode-test-" });
    }
  } else {
    scratch = await Deno.makeTempDir({ prefix: "maieutics-vscode-test-" });
  }
  // Canonicalize: on macOS /tmp is a symlink to /private/tmp, and VS Code
  // reports canonical fsPaths in its diagnostics URIs — an uncanonical
  // workspace root fails the problems answer's workspace-prefix filter.
  return await Deno.realPath(scratch);
}

/** The pollable child on platforms that start the binary directly; undefined
 * on macOS, where `open` hands the app to Launch Services and exits. */
interface Launch {
  child?: Deno.ChildProcess;
}

function delay(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}

/** Flags shared by every launch shape; the caller appends the workspace
 * folder as the trailing positional — the tests' only workspace root. */
function launchFlags(
  extensionRoot: string,
  testsPath: string,
  userDataDir: string,
  extensionsDir: string,
): string[] {
  return [
    `--extensionDevelopmentPath=${extensionRoot}`,
    `--extensionTestsPath=${testsPath}`,
    "--disable-extensions",
    "--disable-gpu",
    "--remote-debugging-port=0",
    // Hidden Launch Services windows still need to deliver Chromium's layout frames.
    "--disable-background-timer-throttling",
    "--disable-renderer-backgrounding",
    "--disable-backgrounding-occluded-windows",
    "--no-sandbox",
    "--disable-updates",
    "--skip-welcome",
    "--skip-release-notes",
    "--disable-workspace-trust",
    ...(Deno.env.get("MAIEUTICS_VSCODE_DIAGNOSTICS_DIR") !== undefined ? ["--log=debug"] : []),
    `--user-data-dir=${userDataDir}`,
    `--extensions-dir=${extensionsDir}`,
  ];
}

/** Install the editor language pack into the same isolated profile used for the test. */
async function installLanguagePack(
  install: ResolvedInstall,
  pack: string,
  locale: string,
  userDataDir: string,
  extensionsDir: string,
): Promise<void> {
  const mac = Deno.build.os === "darwin";
  const executable = mac
    ? join(install.target, "Contents", "Resources", "app", "bin", "code")
    : install.target;
  const launcherArgs = mac
    ? []
    : [join(dirname(install.target), "resources", "app", "out", "cli.js")];
  const result = await new Deno.Command(executable, {
    env: mac ? { VSCODE_IPC_HOOK_CLI: "" } : { ELECTRON_RUN_AS_NODE: "1" },
    args: [
      ...launcherArgs,
      `--user-data-dir=${userDataDir}`,
      `--extensions-dir=${extensionsDir}`,
      "--install-extension",
      pack,
    ],
    stdout: "inherit",
    stderr: "inherit",
    signal: AbortSignal.timeout(120_000),
  }).output();
  if (!result.success) {
    throw new Error(`Installing the VS Code language pack exited ${result.code}`);
  }

  // The CLI can install the extension without writing the startup NLS cache.
  // Seed only this isolated profile from the installed pack's own contribution.
  const packIndex = join(userDataDir, "languagepacks.json");
  if (await isFileAsync(packIndex)) return;
  for await (const entry of Deno.readDir(extensionsDir)) {
    if (!entry.isDirectory) continue;
    const directory = join(extensionsDir, entry.name);
    const manifest = JSON.parse(await Deno.readTextFile(join(directory, "package.json"))) as {
      publisher: string;
      name: string;
      version: string;
      contributes?: {
        localizations?: {
          languageId: string;
          languageName: string;
          localizedLanguageName?: string;
          translations: { id: string; path: string }[];
        }[];
      };
    };
    const contribution = manifest.contributes?.localizations?.find(
      ({ languageId }) => languageId.toLowerCase() === locale,
    );
    if (!contribution) continue;
    await Deno.writeTextFile(
      packIndex,
      JSON.stringify({
        [locale]: {
          hash: manifest.version,
          extensions: [{
            extensionIdentifier: { id: `${manifest.publisher}.${manifest.name}` },
            version: manifest.version,
          }],
          translations: Object.fromEntries(
            contribution.translations.map(({ id, path }) => [id, join(directory, path)]),
          ),
          label: contribution.localizedLanguageName ?? contribution.languageName,
        },
      }),
    );
    return;
  }
  throw new Error(`The installed language pack has no contribution for ${locale}`);
}

async function launchAsync(
  install: ResolvedInstall,
  flags: string[],
  workspaceDir: string,
): Promise<Launch> {
  if (Deno.build.os === "darwin") {
    // `open` exits as soon as Launch Services takes the hand-off; its exit
    // code says the bundle launched, nothing about the tests. The verdict
    // travels through the sentinel instead.
    const open = new Deno.Command("open", {
      args: [
        "-n",
        ...(Deno.env.get("MAIEUTICS_VSCODE_FOREGROUND") === "1" ? [] : ["-g", "-j"]),
        "--stdout",
        join(dirname(workspaceDir), "vscode-stdout.log"),
        "--stderr",
        join(dirname(workspaceDir), "vscode-stderr.log"),
        install.target,
        "--args",
        ...flags,
        workspaceDir,
      ],
      stdin: "null",
      stdout: "inherit",
      stderr: "inherit",
    }).spawn();
    const status = await open.status;
    if (!status.success) {
      throw new Error(`open exited with code ${status.code} while launching ${install.target}`);
    }
    return {};
  }

  let command = install.target;
  let args = [...flags, workspaceDir];
  if (Deno.build.os === "linux" && await whichAsync("xvfb-run") !== undefined) {
    // CI's headless boxes have no display; the external xvfb-run wraps the
    // binary in a virtual one. The binary must be xvfb-run's first argument —
    // the VS Code flags belong to it, not to xvfb-run's own option parser. A
    // desktop Linux without xvfb-run still works.
    command = "xvfb-run";
    args = ["-a", install.target, ...flags, workspaceDir];
    console.log("launching under xvfb-run");
  }
  return {
    child: new Deno.Command(command, {
      args,
      stdin: "null",
      stdout: "inherit",
      stderr: "inherit",
    }).spawn(),
  };
}

async function readSentinelAsync(path: string): Promise<Sentinel | undefined> {
  let text: string;
  try {
    text = await Deno.readTextFile(path);
  } catch {
    return undefined; // not written yet
  }
  try {
    const parsed: unknown = JSON.parse(text);
    if (typeof parsed !== "object" || parsed === null) return undefined;
    const candidate = parsed as Sentinel;
    return typeof candidate.ok === "boolean" ? candidate : undefined;
  } catch {
    return undefined; // mid-write; keep polling
  }
}

/** Polls the sentinel until it lands, the child exits, or the budget runs
 * out. The sentinel is the verdict on every platform; a child exit without
 * one (Linux/Windows only) just fails faster than the timeout would. */
async function waitForVerdictAsync(
  sentinelPath: string,
  timeoutMs: number,
  child: Deno.ChildProcess | undefined,
): Promise<Verdict> {
  const deadline = Date.now() + timeoutMs;
  let exitCode: number | undefined;
  for (;;) {
    const sentinel = await readSentinelAsync(sentinelPath);
    if (sentinel !== undefined) {
      if (sentinel.ok) return { ok: true };
      const failed = sentinel.failed ?? [];
      return {
        ok: false,
        reason: `the extension-host tests failed: ${sentinel.error ?? "(no error reported)"}${
          failed.length > 0 ? ` (failed: ${failed.join("; ")})` : ""
        }`,
      };
    }
    if (exitCode !== undefined) {
      return {
        ok: false,
        reason: `VS Code exited with code ${exitCode} without writing ${sentinelPath}`,
      };
    }
    if (Date.now() >= deadline) {
      return { ok: false, reason: `timed out after ${timeoutMs}ms without ${sentinelPath}` };
    }
    const tick = delay(PollIntervalMs).then(() => "tick" as const);
    if (child === undefined) {
      await tick;
      continue;
    }
    const outcome = await Promise.race([tick, child.status.then(() => "exit" as const)]);
    if (outcome === "exit") {
      const status = await child.status;
      exitCode = status.code;
    }
  }
}

/** Reaps this run's instance by its unique user-data-dir substring — on macOS
 * `open` left no child handle, and helper processes can outlive a fast exit
 * elsewhere. pkill reports 1 when nothing matches, which is fine. */
async function killInstanceAsync(userDataDir: string): Promise<void> {
  if (Deno.build.os === "windows") return;
  try {
    await new Deno.Command("pkill", {
      args: ["-f", userDataDir],
      stdin: "null",
      stdout: "null",
      stderr: "null",
    }).output();
  } catch {
    // No pkill on this box; the isolated scratch tree collides with nothing.
  }
}

/** Copy only the isolated editor's logs and verdict, without following symlinks. */
async function copyLogsAsync(source: string, destination: string): Promise<void> {
  await Deno.mkdir(destination, { recursive: true });
  for await (const entry of Deno.readDir(source)) {
    const from = join(source, entry.name);
    const to = join(destination, entry.name);
    if (entry.isDirectory) await copyLogsAsync(from, to);
    else if (entry.isFile) await Deno.copyFile(from, to);
  }
}

async function collectDiagnosticsAsync(scratch: string, result: string): Promise<void> {
  const destination = Deno.env.get("MAIEUTICS_VSCODE_DIAGNOSTICS_DIR");
  if (destination !== undefined) {
    await Deno.mkdir(destination, { recursive: true });
    await Deno.writeTextFile(join(destination, "runner-result.txt"), result);
    const sentinel = join(scratch, "workspace", SentinelFileName);
    if (await isFileAsync(sentinel)) {
      await Deno.copyFile(sentinel, join(destination, SentinelFileName));
    }
    const logs = join(scratch, "user-data-dir", "logs");
    if (await isDirectoryAsync(logs)) await copyLogsAsync(logs, join(destination, "vscode-logs"));
  }
  for (const name of ["vscode-stdout.log", "vscode-stderr.log"]) {
    const source = join(scratch, name);
    if (!await isFileAsync(source)) continue;
    if (destination !== undefined) await Deno.copyFile(source, join(destination, name));
    const text = await Deno.readTextFile(source);
    console.log(`${name} (last 8000 characters):\n${text.slice(-8000)}`);
  }
}

async function mainAsync(): Promise<number> {
  // The extension root is the runner's parent directory, independent of the
  // working directory the task was invoked from.
  const extensionRoot = fileURLToPath(new URL("../", import.meta.url)).replace(/[\\/]+$/, "");
  const testsPath = join(extensionRoot, "dist", "test", "extensionHost.cjs");
  if (!await isFileAsync(testsPath)) {
    throw new Error(`${testsPath} is missing — run 'deno task build:test' first`);
  }

  const timeoutMs = Number(Deno.env.get("MAIEUTICS_VSCODE_TIMEOUT_MS") ?? "600000");
  if (!Number.isFinite(timeoutMs) || timeoutMs <= 0) {
    throw new Error(
      `MAIEUTICS_VSCODE_TIMEOUT_MS must be a positive number of milliseconds (got ${timeoutMs})`,
    );
  }

  const install = await resolveInstallAsync();
  const requestedLocale = Deno.env.get("MAIEUTICS_VSCODE_TEST_LOCALE");
  const languagePack = Deno.env.get("MAIEUTICS_VSCODE_TEST_LANGUAGE_PACK");
  const locale = requestedLocale === undefined
    ? undefined
    : Intl.getCanonicalLocales(requestedLocale)[0].toLowerCase();

  const scratch = await makeScratchDirAsync();
  const notebookFixture = await createNotebookFixture(scratch);
  const userDataDir = join(scratch, "user-data-dir");
  const extensionsDir = join(scratch, "extensions-dir");
  const workspaceDir = join(scratch, "workspace");
  for (const dir of [userDataDir, extensionsDir, workspaceDir]) {
    await Deno.mkdir(dir, { recursive: true });
  }
  // Apply before workbench startup; workspace settings arrive too late for
  // built-in Chat's initial focus and application-scoped configuration.
  const userSettingsDir = join(userDataDir, "User");
  await Deno.mkdir(userSettingsDir, { recursive: true });
  await Deno.writeTextFile(
    join(userSettingsDir, "settings.json"),
    JSON.stringify({
      "chat.disableAIFeatures": true,
      "workbench.startupEditor": "none",
      "workbench.secondarySideBar.defaultVisibility": "hidden",
    }),
  );
  // Start in workspace-file mode so adding a second root does not require an
  // interactive folder-to-workspace transition in the hidden test window.
  const workspaceFile = join(scratch, "test.code-workspace");
  await Deno.writeTextFile(
    workspaceFile,
    JSON.stringify({
      folders: [{ path: workspaceDir }],
      settings: {
        "maieutics.executablePath": join(scratch, "not-a-real-kernel"),
        "maieutics.testFilter": Deno.env.get("MAIEUTICS_VSCODE_TEST_FILTER"),
        "maieutics.testLocale": locale,
        "maieutics.testDevToolsPortFile": join(userDataDir, "DevToolsActivePort"),
      },
    }),
  );

  console.log(`VS Code: ${install.target} (${install.source})`);
  console.log(`scratch: ${scratch}`);
  console.log(`timeout: ${timeoutMs}ms`);

  let result = "Editor launch request did not complete";
  try {
    if (locale && languagePack) {
      result = `Installing the language pack for ${locale}`;
      await installLanguagePack(install, languagePack, locale, userDataDir, extensionsDir);
    }
    const launch = await launchAsync(
      install,
      [
        ...launchFlags(extensionRoot, testsPath, userDataDir, extensionsDir),
        `--extensionDevelopmentPath=${notebookFixture}`,
        ...(locale ? [`--locale=${locale}`] : []),
      ],
      workspaceFile,
    );
    result = "Editor launch request accepted; waiting for extension-host verdict";
    const verdict = await waitForVerdictAsync(
      join(workspaceDir, SentinelFileName),
      timeoutMs,
      launch.child,
    );
    result = verdict.ok ? "extension-host tests passed" : verdict.reason;
    if (!verdict.ok) {
      console.error(`vscode_runner: ${verdict.reason}`);
      return 1;
    }
    console.log("vscode_runner: extension-host tests passed");
    return 0;
  } catch (error) {
    result = error instanceof Error ? (error.stack ?? error.message) : String(error);
    throw error;
  } finally {
    try {
      // Preserve the failure before termination adds its own exit messages.
      await collectDiagnosticsAsync(scratch, result);
    } catch (error) {
      console.error(`vscode_runner: could not collect diagnostics: ${String(error)}`);
    }
    await killInstanceAsync(userDataDir);
    // Give the reaped instance a moment to finish writing before the tree
    // under it disappears.
    await delay(500);
    await Deno.remove(scratch, { recursive: true }).catch((error: unknown) => {
      console.error(`vscode_runner: could not remove ${scratch}: ${String(error)}`);
    });
  }
}

try {
  Deno.exit(await mainAsync());
} catch (error) {
  console.error(`vscode_runner: ${error instanceof Error ? error.message : String(error)}`);
  Deno.exit(1);
}

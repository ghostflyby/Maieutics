/// <reference lib="deno.ns" />
/** Prepares isolated fixtures for VS Code's official desktop extension test runner. */
import { basename, dirname, join } from "node:path";
import { fileURLToPath } from "node:url";
import console from "node:console";
import {
  downloadAndUnzipVSCode,
  resolveCliPathFromVSCodeExecutablePath,
  runTests,
} from "@vscode/test-electron";

const SentinelFileName = "sentinel.json";

const PlatformDefaults: Partial<Record<string, string>> = {
  darwin: "/Applications/Visual Studio Code.app",
  linux: "/usr/share/code/code",
};

interface ResolvedInstall {
  target: string;
  source: string;
}

/** The sentinel's shape — only what the runner reads; the entry may carry
 * extra fields, unknown ones are ignored. */
interface Sentinel {
  ok: boolean;
}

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

async function macExecutableAsync(path: string): Promise<string | undefined> {
  const app = await enclosingAppAsync(path);
  if (!app) return undefined;
  const result = await new Deno.Command("plutil", {
    args: ["-extract", "CFBundleExecutable", "raw", "-o", "-", join(app, "Contents", "Info.plist")],
    stderr: "null",
  }).output();
  if (!result.success) return undefined;
  const name = new TextDecoder().decode(result.stdout).trim();
  if (!name || basename(name) !== name) return undefined;
  const executable = join(app, "Contents", "MacOS", name);
  return await isFileAsync(executable) ? executable : undefined;
}

/** Resolve the Electron binary behind the Linux `code` CLI wrapper. */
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
      const executable = await macExecutableAsync(override);
      if (!executable) throw new Error(`No VS Code executable in the app at ${override}`);
      return { target: executable, source: "MAIEUTICS_VSCODE_PATH" };
    }
    if (!await isFileAsync(override)) {
      throw new Error(`MAIEUTICS_VSCODE_PATH is set but does not point to a file: ${override}`);
    }
    return { target: override, source: "MAIEUTICS_VSCODE_PATH" };
  }

  const cli = await whichAsync("code");
  if (Deno.build.os === "darwin" && cli !== undefined) {
    const executable = await macExecutableAsync(cli);
    if (executable) return { target: executable, source: "realpath(which code)" };
  }
  if (Deno.build.os === "linux" && cli !== undefined) {
    const binary = await linuxBinaryBehindCliAsync(cli);
    if (binary !== undefined) return { target: binary, source: "realpath(which code) beside bin/" };
  }

  const platformDefault = PlatformDefaults[Deno.build.os];
  if (platformDefault !== undefined) {
    const executable = Deno.build.os === "darwin"
      ? await macExecutableAsync(platformDefault)
      : await isFileAsync(platformDefault)
      ? platformDefault
      : undefined;
    if (executable) return { target: executable, source: `platform default (${Deno.build.os})` };
  }

  const version = Deno.env.get("MAIEUTICS_VSCODE_VERSION") ?? "stable";
  console.log(`no local VS Code found — downloading ${version} via @vscode/test-electron…`);
  const executablePath = await downloadAndUnzipVSCode(version);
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

/** Install the editor language pack into the same isolated profile used for the test. */
async function installLanguagePack(
  install: ResolvedInstall,
  pack: string,
  locale: string,
  userDataDir: string,
  extensionsDir: string,
): Promise<void> {
  const mac = Deno.build.os === "darwin";
  const executable = mac ? resolveCliPathFromVSCodeExecutablePath(install.target) : install.target;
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

async function readSentinelAsync(path: string): Promise<Sentinel | undefined> {
  try {
    const parsed: unknown = JSON.parse(await Deno.readTextFile(path));
    if (typeof parsed !== "object" || parsed === null) return undefined;
    const candidate = parsed as Sentinel;
    return typeof candidate.ok === "boolean" ? candidate : undefined;
  } catch {
    return undefined;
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
  if (!Number.isInteger(timeoutMs) || timeoutMs <= 0 || timeoutMs > 2_147_483_647) {
    throw new Error(
      `MAIEUTICS_VSCODE_TIMEOUT_MS must be an integer from 1 to 2147483647 (got ${timeoutMs})`,
    );
  }

  const install = await resolveInstallAsync();
  const requestedLocale = Deno.env.get("MAIEUTICS_VSCODE_TEST_LOCALE");
  const languagePack = Deno.env.get("MAIEUTICS_VSCODE_TEST_LANGUAGE_PACK");
  const locale = requestedLocale === undefined
    ? undefined
    : Intl.getCanonicalLocales(requestedLocale)[0].toLowerCase();

  const scratch = await makeScratchDirAsync();
  let result = "Preparing VS Code test fixtures";
  try {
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
    // interactive folder-to-workspace transition in the test window.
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

    if (locale && languagePack) {
      result = `Installing the language pack for ${locale}`;
      await installLanguagePack(install, languagePack, locale, userDataDir, extensionsDir);
    }
    result = "Running VS Code extension tests";
    await runTests({
      vscodeExecutablePath: install.target,
      extensionDevelopmentPath: [extensionRoot, notebookFixture],
      extensionTestsPath: testsPath,
      extensionTestsEnv: {
        MAIEUTICS_VSCODE_TIMEOUT_MS: String(timeoutMs),
        VSCODE_IPC_HOOK_CLI: undefined,
      },
      launchArgs: [
        workspaceFile,
        `--user-data-dir=${userDataDir}`,
        `--extensions-dir=${extensionsDir}`,
        "--disable-extensions",
        "--disable-gpu",
        "--remote-debugging-port=0",
        "--disable-background-timer-throttling",
        "--disable-renderer-backgrounding",
        "--disable-backgrounding-occluded-windows",
        ...(locale ? [`--locale=${locale}`] : []),
        ...(Deno.env.get("MAIEUTICS_VSCODE_DIAGNOSTICS_DIR") !== undefined ? ["--log=debug"] : []),
      ],
    });
    if (!(await readSentinelAsync(join(workspaceDir, SentinelFileName)))?.ok) {
      throw new Error("VS Code exited without recording a successful extension-host verdict");
    }
    result = "extension-host tests passed";
    console.log("vscode_runner: extension-host tests passed");
    return 0;
  } catch (error) {
    result = error instanceof Error ? (error.stack ?? error.message) : String(error);
    throw error;
  } finally {
    try {
      await collectDiagnosticsAsync(scratch, result);
    } catch (error) {
      console.error(`vscode_runner: could not collect diagnostics: ${String(error)}`);
    }
    await Deno.remove(scratch, { recursive: true });
  }
}

try {
  Deno.exit(await mainAsync());
} catch (error) {
  console.error(`vscode_runner: ${error instanceof Error ? error.message : String(error)}`);
  Deno.exit(1);
}

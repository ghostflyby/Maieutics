/// <reference lib="deno.ns" />
import { assertEquals, assertRejects } from "@std/assert";
import { join } from "node:path";
import { tmpdir } from "node:os";
import type { FrontendClient } from "./client.ts";
import {
  initialProjectStatuses,
  localProjectPaths,
  type ProjectFolder,
  ProjectMounts,
  WorkspaceRootResolver,
} from "./projectMounts.ts";

const home = join(tmpdir(), "agent-home");
const first = join(tmpdir(), "ide-project");
const second = join(tmpdir(), "second project");

Deno.test("multi-root IDE workspaces register every disk project, including same-name projects", async () => {
  const a = join(tmpdir(), "one", "api");
  const b = join(tmpdir(), "two", "api");
  const commands: string[] = [];
  const mounts = new ProjectMounts(client((text) => {
    commands.push(text);
    return Promise.resolve("");
  }));
  try {
    const paths = localProjectPaths([
      { uri: { scheme: "file", fsPath: a } },
      { uri: { scheme: "maieutics", fsPath: "/sessions" } },
      { uri: { scheme: "file", fsPath: b } },
      { uri: { scheme: "file", fsPath: second } },
    ]);
    await mounts.sync(paths);
    assertEquals(commands, [
      `%workspace open ${a}`,
      `%workspace open ${b}`,
      `%workspace open ${second}`,
    ]);
  } finally {
    await mounts.dispose();
  }
});

Deno.test("a failed project does not prevent later workspace projects from registering", async () => {
  const commands: string[] = [];
  const mounts = new ProjectMounts(client((text) => {
    commands.push(text);
    return text.endsWith(first) ? Promise.reject(new Error("first failed")) : Promise.resolve("");
  }));
  try {
    await assertRejects(() => mounts.sync([first, second]), AggregateError, "first failed");
    assertEquals(commands, [`%workspace open ${first}`, `%workspace open ${second}`]);
  } finally {
    await mounts.dispose();
  }
});

function client(execute: (text: string, signal?: AbortSignal) => Promise<string>) {
  return {
    capabilities: () => Promise.resolve({ workspaceRoot: home }),
    executeCommand: execute,
  } as Pick<FrontendClient, "capabilities" | "executeCommand">;
}

Deno.test("IDE projects register through kernel links without overriding home or granting permissions", async () => {
  const commands: string[] = [];
  const mounts = new ProjectMounts(client((text) => {
    commands.push(text);
    return Promise.resolve("");
  }));
  try {
    await mounts.sync([home, first, first, second]);
    await mounts.sync([first, second]);
    assertEquals(commands, [`%workspace open ${first}`, `%workspace open ${second}`]);
  } finally {
    await mounts.dispose();
  }
});

Deno.test("concurrent project syncs serialize, deduplicate and accept newly added roots", async () => {
  const entered = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  const commands: string[] = [];
  const mounts = new ProjectMounts(client(async (text) => {
    commands.push(text);
    if (commands.length === 1) {
      entered.resolve();
      await release.promise;
    }
    return "";
  }));
  try {
    const a = mounts.sync([first]);
    await entered.promise;
    const b = mounts.sync([first, second]);
    assertEquals(commands, [`%workspace open ${first}`]);
    release.resolve();
    await Promise.all([a, b]);
    assertEquals(commands, [`%workspace open ${first}`, `%workspace open ${second}`]);
  } finally {
    release.resolve();
    await mounts.dispose();
  }
});

Deno.test("failed mounts retry without repeating successful registrations", async () => {
  let fail = true;
  const commands: string[] = [];
  const mounts = new ProjectMounts(client((text) => {
    commands.push(text);
    if (text.endsWith(second) && fail) {
      fail = false;
      return Promise.reject(new Error("mount failed"));
    }
    return Promise.resolve("");
  }));
  try {
    await assertRejects(() => mounts.sync([first, second]), Error, "mount failed");
    await mounts.sync([first, second]);
    assertEquals(commands, [
      `%workspace open ${first}`,
      `%workspace open ${second}`,
      `%workspace open ${second}`,
    ]);
  } finally {
    await mounts.dispose();
  }
});

Deno.test("disposal cancels and joins a pending registration without closing kernel links", async () => {
  const entered = Promise.withResolvers<void>();
  const mounts = new ProjectMounts(client((_text, signal) =>
    new Promise((_resolve, reject) => {
      entered.resolve();
      signal?.addEventListener("abort", () => reject(signal.reason), { once: true });
    })
  ));
  const pending = mounts.sync([first]);
  const rejected = assertRejects(() => pending);
  await entered.promise;
  await mounts.dispose();
  await rejected;
  await assertRejects(() => mounts.sync([second]), Error, "disposed");
});

Deno.test("project paths containing command syntax are unambiguous and multiline paths fail before dispatch", async () => {
  const commands: string[] = [];
  const mounts = new ProjectMounts(client((text) => {
    commands.push(text);
    return Promise.resolve("");
  }));
  try {
    const unusual = join(tmpdir(), "project as alias");
    await mounts.sync([unusual]);
    assertEquals(commands, [`%workspace open ${unusual} as project_as_alias`]);
    await assertRejects(
      () => mounts.sync([join(tmpdir(), "bad\npath")]),
      Error,
      "cannot be represented",
    );
    assertEquals(commands.length, 1);
  } finally {
    await mounts.dispose();
  }
});

Deno.test("folder registration distinguishes pending, registered, failed, and unsupported outcomes", async () => {
  const entered = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  const commands: string[] = [];
  const mounts = new ProjectMounts(client(async (text) => {
    commands.push(text);
    if (text.endsWith(first)) {
      entered.resolve();
      await release.promise;
      throw new Error("Bearer folder-secret failed at https://user:pass@example.test/x?token=abc");
    }
    return "";
  }));
  const folders: ProjectFolder[] = [
    {
      name: "first",
      uri: { scheme: "file", fsPath: first, toString: () => `file://${first}` },
    },
    {
      name: "remote",
      uri: {
        scheme: "vscode-remote",
        fsPath: "/work",
        toString: () => "vscode-remote://user:pass@host/work?token=secret",
      },
    },
    {
      name: "second",
      uri: { scheme: "file", fsPath: second, toString: () => `file://${second}` },
    },
  ];
  try {
    const pending = mounts.syncFolders(folders);
    await entered.promise;
    assertEquals(mounts.statuses().map(({ name, state }) => [name, state]), [
      ["first", "pending"],
      ["remote", "unsupported"],
      ["second", "pending"],
    ]);
    release.resolve();
    await assertRejects(() => pending, AggregateError, "folder-secret");
    const statuses = mounts.statuses();
    assertEquals(statuses.map(({ name, state }) => [name, state]), [
      ["first", "failed"],
      ["remote", "unsupported"],
      ["second", "registered"],
    ]);
    assertEquals(statuses[1].uri, "vscode-remote://host/work?token=%5Bredacted%5D");
    const error = statuses[0].error ?? "";
    assertEquals(error.includes("folder-secret"), false);
    assertEquals(error.includes("user:pass"), false);
    assertEquals(error.includes("token=abc"), false);
    assertEquals(commands, [
      `%workspace open ${first}`,
      `%workspace open ${second}`,
    ]);
  } finally {
    release.resolve();
    await mounts.dispose();
  }
});

Deno.test("initial folder status never marks a non-file URI registered", () => {
  const statuses = initialProjectStatuses([{
    name: "remote",
    uri: { scheme: "vscode-remote", fsPath: "/work", toString: () => "vscode-remote://host/work" },
  }, {
    name: "local",
    uri: { scheme: "file", fsPath: first, toString: () => `file://${first}` },
  }]);
  assertEquals(statuses.map(({ name, state }) => [name, state]), [
    ["remote", "unsupported"],
    ["local", "pending"],
  ]);
});

Deno.test("concurrent syncs started before registration begins share one project task", async () => {
  const entered = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  const commands: string[] = [];
  const mounts = new ProjectMounts(client(async (text) => {
    commands.push(text);
    entered.resolve();
    await release.promise;
    return "";
  }));
  try {
    const a = mounts.sync([first]);
    const b = mounts.sync([first]);
    let firstSettled = false;
    let secondSettled = false;
    void a.then(() => firstSettled = true, () => firstSettled = true);
    void b.then(() => secondSettled = true, () => secondSettled = true);
    await entered.promise;
    await Promise.resolve();
    assertEquals([firstSettled, secondSettled], [false, false]);
    release.resolve();
    await Promise.all([a, b]);
    assertEquals(commands, [`%workspace open ${first}`]);
    assertEquals(mounts.statuses().map(({ state }) => state), ["registered"]);
  } finally {
    release.resolve();
    await mounts.dispose();
  }
});

Deno.test("registration timeouts mark every hanging project failed", async () => {
  const commands: string[] = [];
  const mounts = new ProjectMounts(
    client((_text, signal) => {
      commands.push(_text);
      return new Promise((_resolve, reject) => {
        signal?.addEventListener("abort", () => reject(signal.reason), { once: true });
      });
    }),
    20,
  );
  try {
    await assertRejects(
      () => mounts.sync([first, second]),
      AggregateError,
      "timed out",
    );
    assertEquals(commands, [`%workspace open ${first}`]);
    const statuses = mounts.statuses();
    assertEquals(statuses.map(({ name, state }) => [name, state]), [
      [first.split("/").pop(), "failed"],
      [second.split("/").pop(), "failed"],
    ]);
    assertEquals(statuses.every(({ error }) => error?.includes("timed out")), true);
  } finally {
    await mounts.dispose();
  }
});

Deno.test("waitForPending waits for in-flight registration without starting retries", async () => {
  const entered = Promise.withResolvers<void>();
  const release = Promise.withResolvers<void>();
  const commands: string[] = [];
  const mounts = new ProjectMounts(client(async (text) => {
    commands.push(text);
    entered.resolve();
    await release.promise;
    return "";
  }));
  try {
    const syncing = mounts.sync([first]);
    await entered.promise;
    let waited = false;
    const waiting = mounts.waitForPending().then(() => waited = true);
    await Promise.resolve();
    assertEquals(waited, false);
    release.resolve();
    await Promise.all([syncing, waiting]);
    assertEquals(waited, true);
    await mounts.waitForPending();
    assertEquals(commands, [`%workspace open ${first}`]);
  } finally {
    release.resolve();
    await mounts.dispose();
  }
});

Deno.test("waitForPending does not retry a settled project failure", async () => {
  const commands: string[] = [];
  const mounts = new ProjectMounts(client((text) => {
    commands.push(text);
    return Promise.reject(new Error("persistent registration failure"));
  }));
  try {
    await assertRejects(
      () => mounts.sync([first]),
      AggregateError,
      "persistent registration failure",
    );
    assertEquals(commands, [`%workspace open ${first}`]);
    await mounts.waitForPending();
    assertEquals(commands, [`%workspace open ${first}`]);
    assertEquals(mounts.statuses().map(({ state }) => state), ["failed"]);
  } finally {
    await mounts.dispose();
  }
});

Deno.test("multi-workspace servers persist the workspace root in extension storage and mount via HTTP", async () => {
  const created: Array<{ rootPath?: string; label?: string }> = [];
  const mounted: Array<{ workspaceRoot: string; path: string }> = [];
  const commands: string[] = [];
  let storedRoot: string | undefined;
  const editorHome = join(tmpdir(), "managed-workspaces", "demo-12345678");
  const storage = {
    get: () => storedRoot,
    set: (rootPath: string) => {
      storedRoot = rootPath;
    },
  };
  const mounts = new ProjectMounts(
    {
      capabilities: () =>
        Promise.resolve({
          protocolVersion: 1,
          serverVersion: "test",
          session: { id: "s1", turns: 0, persistenceEnabled: true },
          workspaces: { version: 1 },
          workspacesRoot: join(tmpdir(), "managed-workspaces"),
        }),
      executeCommand: (text) => {
        commands.push(text);
        return Promise.resolve("");
      },
      createOrOpenWorkspace: (request) => {
        created.push({ rootPath: request.rootPath, label: request.label });
        return Promise.resolve({
          rootPath: request.rootPath ?? editorHome,
          label: request.label ?? "demo",
          managed: true,
          createdAt: "2026-01-01T00:00:00Z",
          projects: [],
        });
      },
      mountWorkspaceProject: (workspaceRoot, path) => {
        mounted.push({ workspaceRoot, path });
        return Promise.resolve({
          rootPath: workspaceRoot,
          label: "demo",
          managed: true,
          createdAt: "2026-01-01T00:00:00Z",
          projects: [],
        });
      },
    } as
      & Pick<FrontendClient, "capabilities" | "executeCommand">
      & Partial<Pick<FrontendClient, "createOrOpenWorkspace" | "mountWorkspaceProject">>,
    undefined,
    storage,
    () => "demo",
  );
  try {
    await mounts.sync([first, second]);
    assertEquals(commands, []);
    assertEquals(created, [{ rootPath: undefined, label: "demo" }]);
    assertEquals(storedRoot, editorHome);
    assertEquals(mounted, [
      { workspaceRoot: editorHome, path: first },
      { workspaceRoot: editorHome, path: second },
    ]);
    assertEquals(mounts.workspaceRoot, editorHome);
  } finally {
    await mounts.dispose();
  }

  // Reopening with extension storage populated reuses the stored workspaceRoot directly.
  const reopened = new ProjectMounts(
    {
      capabilities: () =>
        Promise.resolve({
          protocolVersion: 1,
          serverVersion: "test",
          session: { id: "s2", turns: 0, persistenceEnabled: true },
          workspaces: { version: 1 },
          workspacesRoot: join(tmpdir(), "managed-workspaces"),
        }),
      executeCommand: () => Promise.resolve(""),
      createOrOpenWorkspace: (request) => {
        created.push({ rootPath: request.rootPath, label: request.label });
        return Promise.resolve({
          rootPath: request.rootPath ?? editorHome,
          label: request.label ?? "demo",
          managed: true,
          createdAt: "2026-01-01T00:00:00Z",
          projects: [],
        });
      },
      mountWorkspaceProject: (workspaceRoot, path) => {
        mounted.push({ workspaceRoot, path });
        return Promise.resolve({
          rootPath: workspaceRoot,
          label: "demo",
          managed: true,
          createdAt: "2026-01-01T00:00:00Z",
          projects: [],
        });
      },
    } as
      & Pick<FrontendClient, "capabilities" | "executeCommand">
      & Partial<Pick<FrontendClient, "createOrOpenWorkspace" | "mountWorkspaceProject">>,
    undefined,
    storage,
    () => "demo",
  );
  try {
    await reopened.sync([first]);
    assertEquals(created[1], { rootPath: editorHome, label: "demo" });
    assertEquals(reopened.workspaceRoot, editorHome);
  } finally {
    await reopened.dispose();
  }
});

Deno.test("shared WorkspaceRootResolver performs a single createOrOpenWorkspace across connection and ProjectMounts", async () => {
  let createCalls = 0;
  let storageWrites = 0;
  let storedRoot: string | undefined;
  const editorHome = join(tmpdir(), "managed-workspaces", "shared-owner-12345678");
  const storage = {
    get: () => storedRoot,
    set: (rootPath: string) => {
      storageWrites++;
      storedRoot = rootPath;
    },
  };
  const client = {
    capabilities: () =>
      Promise.resolve({
        protocolVersion: 1,
        serverVersion: "test",
        session: { id: "s1", turns: 0, persistenceEnabled: true },
        workspaces: { version: 1 },
        workspacesRoot: join(tmpdir(), "managed-workspaces"),
      }),
    executeCommand: () => Promise.resolve(""),
    createOrOpenWorkspace: (request: { rootPath?: string; label?: string }) => {
      createCalls++;
      return Promise.resolve({
        rootPath: request.rootPath ?? editorHome,
        label: request.label ?? "shared",
        managed: true,
        createdAt: "2026-01-01T00:00:00Z",
        projects: [],
      });
    },
    mountWorkspaceProject: (workspaceRoot: string) =>
      Promise.resolve({
        rootPath: workspaceRoot,
        label: "shared",
        managed: true,
        createdAt: "2026-01-01T00:00:00Z",
        projects: [],
      }),
  };
  const resolver = new WorkspaceRootResolver(client, storage, () => "shared");
  const mounts = new ProjectMounts(client, undefined, storage, () => "shared", resolver);
  try {
    const [resolved] = await Promise.all([
      resolver.resolve(),
      mounts.sync([first, second]),
    ]);
    assertEquals(resolved.rootPath, editorHome);
    assertEquals(mounts.workspaceRoot, editorHome);
    assertEquals(createCalls, 1);
    assertEquals(storageWrites, 1);
  } finally {
    await mounts.dispose();
  }
});

/// <reference lib="deno.ns" />
/**
 * Launch-path tests for connect(): the owned child is only reported as
 * exited when it really exited, and the discovery wait succeeds against a
 * healthy child. Fixtures are POSIX shell scripts; the Deno CI job runs on
 * Ubuntu and local development is macOS/Linux.
 */

import { assert, assertEquals, assertRejects } from "@std/assert";
import { createServer } from "node:http";
import { join } from "node:path";
import { connect, sameConnectionConfiguration } from "./connection.ts";

/** Writes a self-contained fixture executable (a POSIX shell script). */
async function makeExecutable(script: string): Promise<string> {
  const path = await Deno.makeTempFile({ prefix: "maieutics-fixture-", suffix: ".sh" });
  await Deno.writeTextFile(path, `#!/bin/sh\n${script}\n`);
  await Deno.chmod(path, 0o755);
  return path;
}

const fakeDiscovery = '{"version":1,"url":"http://127.0.0.1:9","token":"t","pid":1}';

async function healthyCapabilitiesServer(token: string) {
  const server = createServer((request, response) => {
    if (
      request.url !== "/v1/agent/capabilities" ||
      request.headers.authorization !== `Bearer ${token}`
    ) {
      response.writeHead(401, { "content-type": "application/json" });
      response.end('{"code":"unauthorized"}');
      return;
    }
    response.writeHead(200, { "content-type": "application/json" });
    response.end(JSON.stringify({
      protocolVersion: 1,
      serverVersion: "test",
      session: { id: "a".repeat(32), turns: 0, persistenceEnabled: false },
    }));
  });
  await new Promise<void>((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, "127.0.0.1", resolve);
  });
  const address = server.address();
  assert(address !== null && typeof address !== "string");
  let closed = false;
  return {
    url: `http://127.0.0.1:${address.port}`,
    async close() {
      if (closed) return;
      closed = true;
      await new Promise<void>((resolve, reject) => {
        server.close((error) => error ? reject(error) : resolve());
        server.closeAllConnections();
      });
    },
  };
}

Deno.test("disposing an attached connection cancels and joins its shared IDE owner", async () => {
  const path = await Deno.makeTempFile({ prefix: "maieutics-ide-owner-", suffix: ".json" });
  await Deno.writeTextFile(path, fakeDiscovery);
  const connection = await connect({ executablePath: "unused", discoveryFile: path });
  const started = Promise.withResolvers<AbortSignal>();
  const result = Promise.withResolvers<unknown>();
  let answers = 0;
  try {
    const request = connection.client.ideRequests.respond({
      requestId: "close-owner",
      method: "maieutics/documents/apply",
      params: {},
    }, {
      execute: (_method, _params, signal) => {
        if (!signal) throw new Error("Missing request lifetime");
        started.resolve(signal);
        return result.promise;
      },
      submit: () => {
        answers++;
        return Promise.resolve(true);
      },
      log() {},
    }, new AbortController().signal);
    const signal = await started.promise;
    await connection.dispose();
    await request;
    assert(signal.aborted, "Disposal must reach the request's connection owner");
    assertEquals(answers, 0);
  } finally {
    result.resolve(null);
    await connection.dispose();
    await Deno.remove(path);
  }
});

Deno.test("launch never promotes a VS Code project directory to the Agent home", async () => {
  const project = await Deno.makeTempDir({ prefix: "maieutics-project-" });
  const exe = await makeExecutable(`
if [ "$#" -ne 2 ] || [ "$1" != "--frontend-discovery" ]; then
  echo 'Unexpected project-to-home startup override' >&2
  exit 27
fi
printf '${fakeDiscovery}' > "$2"
exec sleep 5`);
  try {
    // Stale structural callers may still carry this property; it must never become --workspace.
    const options = { executablePath: exe, workspaceRoot: project };
    const connection = await connect(options);
    try {
      assert(connection.client !== undefined);
      assertEquals(await Array.fromAsync(Deno.readDir(project)), []);
    } finally {
      await connection.dispose();
    }
  } finally {
    await Deno.remove(exe).catch(() => {});
    await Deno.remove(project, { recursive: true });
  }
});

Deno.test("connect launches, reads discovery from a healthy child, and owns it", async () => {
  // `$2` is the --frontend-discovery path connect() passes.
  const exe = await makeExecutable(`printf '${fakeDiscovery}' > "$2"; exec sleep 5`);
  try {
    const connection = await connect({ executablePath: exe });
    assert(connection.client !== undefined);
    await connection.dispose();
  } finally {
    await Deno.remove(exe).catch(() => {});
  }
});

Deno.test("connect rejects (never hangs) when the executable cannot spawn", async () => {
  // The error event fires asynchronously; the catch path must still settle.
  await assertRejects(
    () => connect({ executablePath: "/nonexistent/maieutics-binary" }),
    Error,
    "could not be started",
  );
});

Deno.test("connect reports a real exit code before discovery", async () => {
  const exe = await makeExecutable("exit 3");
  try {
    const error = await assertRejects(
      () => connect({ executablePath: exe }),
      Error,
      "code 3",
    );
    assert(error.message.includes("before publishing discovery"));
  } finally {
    await Deno.remove(exe).catch(() => {});
  }
});

Deno.test("connect reports a signal kill before discovery", async () => {
  const exe = await makeExecutable("kill -9 $$");
  try {
    const error = await assertRejects(
      () => connect({ executablePath: exe }),
      Error,
      "signal SIGKILL",
    );
    assert(error.message.includes("before publishing discovery"));
  } finally {
    await Deno.remove(exe).catch(() => {});
  }
});

Deno.test("a launched connection publishes unexpected child exit and becomes unavailable", async () => {
  const directory = await Deno.makeTempDir({ prefix: "maieutics-exit-" });
  const control = join(directory, "release.fifo");
  const fifo = await new Deno.Command("mkfifo", { args: [control] }).output();
  assert(fifo.success, "The exit fixture requires mkfifo");
  const exe = await makeExecutable(`
printf '${fakeDiscovery}' > "$2"
IFS= read -r _ < '${control}'
exit 0`);
  let connection: Awaited<ReturnType<typeof connect>> | undefined;
  try {
    connection = await connect({ executablePath: exe });
    assert(connection.isAlive);
    assert(await connection.verify());
    const exited = Promise.withResolvers<string>();
    connection.onDidExit((reason) => exited.resolve(reason));
    await Deno.writeTextFile(control, "exit\n");
    assertEquals(await exited.promise, "code 0");
    assert(!connection.isAlive);
    assert(!(await connection.verify()));
  } finally {
    await connection?.dispose();
    await Deno.remove(exe).catch(() => {});
    await Deno.remove(directory, { recursive: true }).catch(() => {});
  }
});

Deno.test("an attached connection verifies health and detects rewritten or dead targets", async () => {
  const path = await Deno.makeTempFile({ prefix: "maieutics-attach-", suffix: ".json" });
  const server = await healthyCapabilitiesServer("initial-token");
  const discovery = JSON.stringify({
    version: 1,
    url: server.url,
    token: "initial-token",
    pid: 1,
  });
  await Deno.writeTextFile(path, discovery);
  try {
    const connection = await connect({ executablePath: "unused", discoveryFile: path });
    try {
      assert(connection.isAlive);
      assert(await connection.verify());
      await Deno.writeTextFile(
        path,
        '{"version":1,"url":"http://127.0.0.1:11","token":"replacement","pid":2}',
      );
      assert(!(await connection.verify()));
      await Deno.writeTextFile(path, discovery);
      await server.close();
      assert(!(await connection.verify()));
    } finally {
      await connection.dispose();
    }
  } finally {
    await server.close();
    await Deno.remove(path);
  }
});

Deno.test("connection configuration identity compares mode and target", () => {
  assert(sameConnectionConfiguration(
    { mode: "attach", discoveryFile: "/config/a.json" },
    { mode: "attach", discoveryFile: "/config/a.json" },
  ));
  assert(
    !sameConnectionConfiguration(
      { mode: "attach", discoveryFile: "/config/a.json" },
      { mode: "attach", discoveryFile: "/config/b.json" },
    ),
  );
  assert(
    !sameConnectionConfiguration(
      { mode: "attach", discoveryFile: "/config/a.json" },
      { mode: "launch", executablePath: "maieutics" },
    ),
  );
  assert(sameConnectionConfiguration(
    { mode: "launch", executablePath: "maieutics" },
    { mode: "launch", executablePath: "maieutics" },
  ));
  assert(
    !sameConnectionConfiguration(
      { mode: "launch", executablePath: "maieutics" },
      { mode: "launch", executablePath: "/opt/maieutics" },
    ),
  );
});

Deno.test("intentional disposal does not publish an unexpected exit", async () => {
  const exe = await makeExecutable(`printf '${fakeDiscovery}' > "$2"; exec sleep 5`);
  try {
    const connection = await connect({ executablePath: exe });
    let exits = 0;
    connection.onDidExit(() => exits++);
    await connection.dispose();
    await Promise.resolve();
    assertEquals(exits, 0);
    assert(!connection.isAlive);
  } finally {
    await Deno.remove(exe).catch(() => {});
  }
});

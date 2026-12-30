import { assertEquals } from "@std/assert";
import { connect, events, terminal } from "./mod.ts";

Deno.test("connect fails without an env address", () => {
  const previous = Deno.env.get("MAIEUTICS_REPL_IPC");
  Deno.env.delete("MAIEUTICS_REPL_IPC");
  try {
    let threw = false;
    try {
      connect();
    } catch {
      threw = true;
    }
    if (!threw) {
      throw new Error("expected connect() to fail without MAIEUTICS_REPL_IPC");
    }
  } finally {
    if (previous !== undefined) {
      Deno.env.set("MAIEUTICS_REPL_IPC", previous);
    }
  }
});

Deno.test("connect uses an explicit address", () => {
  const client = connect({ address: "/tmp/probe.sock" });
  if (client.address !== "/tmp/probe.sock") {
    throw new Error(`unexpected address: ${client.address}`);
  }
});

Deno.test("connect returns a complete client shape", () => {
  const client = connect({ address: "/tmp/probe.sock" });
  if (typeof client.health !== "function") {
    throw new Error("client is missing health");
  }
  if (typeof client.tools.invoke !== "function") {
    throw new Error("client is missing tools.invoke");
  }
  if (typeof client.tools.list !== "function") {
    throw new Error("client is missing tools.list");
  }
  if (!(client.events instanceof EventTarget)) {
    throw new Error("client.events is not an EventTarget");
  }
  if (typeof client.comm.open !== "function") {
    throw new Error("client is missing comm.open");
  }
});

Deno.test("module events is an EventTarget", () => {
  if (!(events instanceof EventTarget)) {
    throw new Error("module events is not an EventTarget");
  }
});

Deno.test("the injected namespace exposes the same terminal methods as independent clients", () => {
  const client = connect({ address: "/tmp/probe.sock" });
  for (const name of Object.keys(client.terminal) as (keyof typeof terminal)[]) {
    if (typeof terminal[name] !== "function") throw new Error("Missing terminal method " + name);
  }
});

Deno.test("spawnSubagent forwards the optional profile", async () => {
  const bodies: Record<string, unknown>[] = [];
  const handler = async (request: Request): Promise<Response> => {
    const url = new URL(request.url);
    if (request.method === "POST" && url.pathname === "/v1/model/subagents") {
      bodies.push(await request.json() as Record<string, unknown>);
      return Response.json({
        childSessionId: "child-session",
        runId: "run-1",
        taskUri: "task://agent/session/run-1",
      });
    }
    if (request.method === "GET" && url.pathname === "/v1/tasks") {
      return Response.json({
        uri: "task://agent/session/run-1",
        kind: "agent",
        status: "complete",
      });
    }
    return Response.json({ code: "not_found", message: "missing" }, { status: 404 });
  };

  const directory = await Deno.makeTempDir();
  const socketPath = `${directory}/control.sock`;
  let address: string;
  let shutdown: () => Promise<void>;
  if (Deno.build.os === "windows") {
    const server = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, handler);
    address = `127.0.0.1:${server.addr.port}`;
    shutdown = () => server.shutdown();
  } else {
    const server = Deno.serve({ transport: "unix", path: socketPath, onListen() {} }, handler);
    address = socketPath;
    shutdown = () => server.shutdown();
  }
  try {
    const client = connect({ address });
    await client.model.spawnSubagent({
      input: "Investigate",
      profile: "researcher",
      sessionId: "session-1",
    });
    await client.model.spawnSubagent({ input: "Continue", sessionId: "session-1" });

    assertEquals(bodies[0].profile, "researcher");
    assertEquals(bodies[0].input, "Investigate");
    assertEquals(bodies[1].profile, undefined);
  } finally {
    await shutdown();
    await Deno.remove(directory, { recursive: true });
  }
});

Deno.test("tools.list returns script tool schemas from /v1/tools", async () => {
  const handler = (request: Request): Response => {
    const url = new URL(request.url);
    if (request.method === "GET" && url.pathname === "/v1/tools") {
      return Response.json({
        tools: [
          {
            name: "read_text",
            description: "Reads UTF-8 text.",
            inputSchema: { type: "object", properties: { uri: { type: "string" } } },
          },
        ],
      });
    }
    return Response.json({ code: "not_found", message: "missing" }, { status: 404 });
  };

  const directory = await Deno.makeTempDir();
  const socketPath = `${directory}/control.sock`;
  let address: string;
  let shutdown: () => Promise<void>;
  if (Deno.build.os === "windows") {
    const server = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, handler);
    address = `127.0.0.1:${server.addr.port}`;
    shutdown = () => server.shutdown();
  } else {
    const server = Deno.serve({ transport: "unix", path: socketPath, onListen() {} }, handler);
    address = socketPath;
    shutdown = () => server.shutdown();
  }
  try {
    const client = connect({ address });
    const listed = await client.tools.list();
    assertEquals(listed.length, 1);
    assertEquals(listed[0].name, "read_text");
    assertEquals(listed[0].description, "Reads UTF-8 text.");
    assertEquals((listed[0].inputSchema as { type: string }).type, "object");
  } finally {
    await shutdown();
    await Deno.remove(directory, { recursive: true });
  }
});

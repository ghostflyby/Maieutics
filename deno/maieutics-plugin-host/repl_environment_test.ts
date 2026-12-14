import { assertEquals } from "@std/assert";
import {
  BROKER_PATH_ENV,
  buildReplChildEnvironment,
  GENERATION_ENV,
  SESSION_ENV,
} from "./repl_environment.ts";

Deno.test("REPL child env layers kernel values over the host environment", () => {
  const env = buildReplChildEnvironment(
    { PATH: "/host/bin", MAIEUTICS_REPL_CLIENT: "host-client", HOST_ONLY: "keep" },
    { MAIEUTICS_REPL_CLIENT: "kernel-client", KERNEL_ONLY: "add" },
    { sessionId: "session-1", generation: 2 },
    undefined,
    false,
  );
  assertEquals(env, {
    PATH: "/host/bin",
    MAIEUTICS_REPL_CLIENT: "kernel-client",
    HOST_ONLY: "keep",
    KERNEL_ONLY: "add",
    MAIEUTICS_REPL_SESSION: "session-1",
    MAIEUTICS_REPL_GENERATION: "2",
  });
});

Deno.test("REPL child env keeps the kernel session identity when provided", () => {
  const env = buildReplChildEnvironment(
    {},
    { [SESSION_ENV]: "kernel-session", [GENERATION_ENV]: "7" },
    { sessionId: "request-session", generation: 1 },
    undefined,
    false,
  );
  assertEquals(env[SESSION_ENV], "kernel-session");
  assertEquals(env[GENERATION_ENV], "7");
});

Deno.test("REPL child env forwards a non-empty broker address", () => {
  const env = buildReplChildEnvironment(
    { MAIEUTICS_PERMISSION_BROKER: "/tmp/host.sock" },
    { [BROKER_PATH_ENV]: "/tmp/kernel.sock" },
    { sessionId: "session-1", generation: 0 },
    "/tmp/host.sock",
    false,
  );
  assertEquals(env[BROKER_PATH_ENV], "/tmp/host.sock");
});

Deno.test("REPL child env omits the broker address when the host has none", () => {
  const env = buildReplChildEnvironment(
    {},
    {},
    { sessionId: "session-1", generation: 0 },
    undefined,
    false,
  );
  assertEquals(Object.hasOwn(env, BROKER_PATH_ENV), false);
});

Deno.test("Windows REPL child env merges case-insensitive names deterministically", () => {
  const env = buildReplChildEnvironment(
    {
      Path: "C:\\host",
      SystemRoot: "C:\\Windows",
      [SESSION_ENV]: "host-session",
    },
    { PATH: "C:\\kernel", maieutics_repl_generation: "3" },
    { sessionId: "session-1", generation: 0 },
    "broker-sock",
    true,
  );
  assertEquals(env, {
    PATH: "C:\\kernel",
    SystemRoot: "C:\\Windows",
    [SESSION_ENV]: "session-1",
    maieutics_repl_generation: "3",
    [BROKER_PATH_ENV]: "broker-sock",
  });
});

Deno.test("POSIX REPL child env preserves case-distinct names", () => {
  const env = buildReplChildEnvironment(
    { Path: "host" },
    { PATH: "kernel" },
    { sessionId: "session-1", generation: 0 },
    undefined,
    false,
  );
  assertEquals(env.Path, "host");
  assertEquals(env.PATH, "kernel");
});

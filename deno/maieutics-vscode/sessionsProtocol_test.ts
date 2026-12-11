/// <reference lib="deno.window" />

import { assertEquals } from "@std/assert";
import { readSessionsRequest } from "./sessionsProtocol.ts";

Deno.test("sessions sidebar protocol validates generation, methods, and session ids", () => {
  assertEquals(
    readSessionsRequest({ version: 1, generation: "gen-1", method: "ready" }, "gen-1"),
    { version: 1, generation: "gen-1", method: "ready" },
  );
  assertEquals(
    readSessionsRequest(
      { version: 1, generation: "gen-1", method: "resume", sessionId: "abc123" },
      "gen-1",
    ),
    { version: 1, generation: "gen-1", method: "resume", sessionId: "abc123" },
  );

  for (const method of ["pin", "archive", "delete"] as const) {
    assertEquals(
      readSessionsRequest(
        { version: 1, generation: "gen-1", method, sessionId: "abc123" },
        "gen-1",
      ),
      { version: 1, generation: "gen-1", method, sessionId: "abc123" },
    );
    assertEquals(
      readSessionsRequest({ version: 1, generation: "gen-1", method }, "gen-1"),
      undefined,
    );
  }

  for (
    const invalid of [
      null,
      [],
      { version: 2, generation: "gen-1", method: "ready" },
      { version: 1, generation: "stale", method: "ready" },
      { version: 1, generation: "gen-1", method: "unknown" },
      { version: 1, generation: "gen-1", method: "resume" },
      { version: 1, generation: "gen-1", method: "resume", sessionId: "" },
      { version: 1, generation: "gen-1", method: "resume", sessionId: "x".repeat(129) },
      { version: 1, generation: "gen-1", method: "new", sessionId: "unexpected" },
    ]
  ) {
    assertEquals(readSessionsRequest(invalid, "gen-1"), undefined);
  }
});

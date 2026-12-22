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

  assertEquals(
    readSessionsRequest(
      { version: 1, generation: "gen-1", method: "setScope", scope: "workspace:file:///repo" },
      "gen-1",
    ),
    {
      version: 1,
      generation: "gen-1",
      method: "setScope",
      scope: "workspace:file:///repo",
    },
  );
  for (const scope of ["current", "all", "unassigned"]) {
    assertEquals(
      readSessionsRequest(
        { version: 1, generation: "gen-1", method: "setScope", scope },
        "gen-1",
      ),
      { version: 1, generation: "gen-1", method: "setScope", scope },
    );
  }
  const longWorkspaceScope = `workspace:${"x".repeat(2048)}`;
  assertEquals(
    readSessionsRequest(
      { version: 1, generation: "gen-1", method: "setScope", scope: longWorkspaceScope },
      "gen-1",
    )?.scope,
    longWorkspaceScope,
  );
  for (const status of ["active", "archived", "all"] as const) {
    assertEquals(
      readSessionsRequest(
        { version: 1, generation: "gen-1", method: "setStatus", status },
        "gen-1",
      ),
      { version: 1, generation: "gen-1", method: "setStatus", status },
    );
  }
  assertEquals(
    readSessionsRequest(
      { version: 1, generation: "gen-1", method: "clearFilters" },
      "gen-1",
    ),
    { version: 1, generation: "gen-1", method: "clearFilters" },
  );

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
      { version: 1, generation: "gen-1", method: "setScope" },
      { version: 1, generation: "gen-1", method: "setScope", scope: "" },
      { version: 1, generation: "gen-1", method: "setScope", scope: "workspace:" },
      { version: 1, generation: "gen-1", method: "setScope", scope: "unknown" },
      { version: 1, generation: "gen-1", method: "setScope", scope: "x".repeat(2049) },
      {
        version: 1,
        generation: "gen-1",
        method: "setScope",
        scope: `workspace:${"x".repeat(2049)}`,
      },
      { version: 1, generation: "gen-1", method: "setStatus" },
      { version: 1, generation: "gen-1", method: "setStatus", status: "pinned" },
      { version: 1, generation: "gen-1", method: "clearFilters", scope: "all" },
    ]
  ) {
    assertEquals(readSessionsRequest(invalid, "gen-1"), undefined);
  }
});

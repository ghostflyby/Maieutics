import { assertEquals, assertStringIncludes } from "@std/assert";
import { renderTerminalFrame } from "./terminalScreen.ts";
import type { TerminalFrame } from "./protocol.ts";

function frame(overrides: Partial<TerminalFrame> = {}): TerminalFrame {
  return {
    type: "terminal.frame",
    sessionId: "terminal",
    state: "idle",
    version: 1,
    columns: 20,
    rows: 3,
    cursor: {
      row: 1,
      column: 2,
      visible: true,
      style: "block",
      blink: false,
      left: "",
      right: "",
      unambiguous: true,
    },
    alternateBuffer: false,
    lines: [
      { row: 0, text: "first" },
      { row: 2, text: "third" },
    ],
    full: true,
    truncated: false,
    omittedCharacters: 0,
    ...overrides,
  };
}

Deno.test("terminal frames redraw every row and place the cursor", () => {
  const rendered = renderTerminalFrame(frame());
  assertStringIncludes(rendered, "\x1b[2J\x1b[H");
  assertStringIncludes(rendered, "first\r\n\r\nthird");
  assertStringIncludes(rendered, "\x1b[2;3H");
});

Deno.test("terminal close frames end the redraw instead of keeping stale rows", () => {
  assertEquals(
    renderTerminalFrame(frame({ type: "terminal.closed" })),
    "\r\n[terminal closed]\r\n",
  );
});

Deno.test("hidden cursors render no placement sequence", () => {
  const rendered = renderTerminalFrame(frame({
    cursor: { ...frame().cursor, visible: false },
  }));
  assertEquals(rendered.includes("\x1b[2;3H"), false);
});

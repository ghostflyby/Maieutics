import type { TerminalFrame } from "./protocol.ts";

/** Renders one bounded terminal frame as an ANSI redraw. The server owns the
 * screen; the viewer never interprets output or echoes input, so the PTY's own
 * echo is the only echo the user sees. */
export function renderTerminalFrame(frame: TerminalFrame): string {
  const closed = frame.type === "terminal.closed";
  const status = closed
    ? frame.exitCode == null
      ? "\r\n[terminal closed]\r\n"
      : `\r\n[terminal exited with code ${frame.exitCode}]\r\n`
    : "";
  if (closed && frame.rows === 0) return status;
  const count = Math.max(frame.rows, (frame.lines.at(-1)?.row ?? -1) + 1, 1);
  const lines = new Array<string>(count).fill("");
  for (const row of frame.lines) {
    if (row.row >= 0 && row.row < count) lines[row.row] = row.text;
  }
  const screen = lines.join("\r\n");
  const cursor =
    !closed && frame.cursor.visible && frame.cursor.row >= 0 && frame.cursor.row < count
      ? `\x1b[${frame.cursor.row + 1};${frame.cursor.column + 1}H`
      : "";
  return `\x1b[2J\x1b[H${screen}${cursor}${status}`;
}

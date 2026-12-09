import * as vscode from "vscode";
import type { TerminalInfo } from "./protocol.ts";
import { renderTerminalFrame } from "./terminalScreen.ts";
import type { FrontendClient } from "./client.ts";

/** One attached terminal session as a VS Code pseudoterminal. */
export class SessionTerminal implements vscode.Pseudoterminal, vscode.Disposable {
  private readonly writes = new vscode.EventEmitter<string>();
  private readonly closes = new vscode.EventEmitter<number>();
  private readonly owner = new AbortController();
  private closed = false;

  constructor(
    private readonly client: FrontendClient,
    private readonly sessionId: string,
    private readonly terminalId: string,
    readonly label: string,
  ) {}

  readonly onDidWrite = this.writes.event;
  readonly onDidClose = this.closes.event;

  open(): void {
    void this.pump();
  }

  close(): void {
    this.dispose();
  }

  handleInput(data: string): void {
    if (this.closed || !data) return;
    void this.client.terminalInput(this.sessionId, this.terminalId, data, this.owner.signal)
      .catch((error) => this.writes.fire(`\r\n[input failed: ${String(error)}]\r\n`));
  }

  setDimensions(): void {
    // The kernel owns a fixed PTY size; resize is not part of the v1 stream.
  }

  dispose(): void {
    if (this.closed) return;
    this.closed = true;
    this.owner.abort();
    this.writes.dispose();
    this.closes.dispose();
  }

  private async pump(): Promise<void> {
    try {
      for await (
        const frame of this.client.terminalFrames(
          this.sessionId,
          this.terminalId,
          this.owner.signal,
        )
      ) {
        if (this.closed) return;
        this.writes.fire(renderTerminalFrame(frame));
        if (frame.type === "terminal.closed") return;
      }
    } catch (error) {
      if (!this.owner.signal.aborted) {
        this.writes.fire(`\r\n[terminal view ended: ${String(error)}]\r\n`);
      }
    } finally {
      if (!this.closed) {
        this.closed = true;
        this.closes.fire(0);
      }
    }
  }
}

/** Owns the pseudoterminals the extension opened, keyed by session and terminal. */
export class TerminalViews implements vscode.Disposable {
  private readonly open = new Map<string, { terminal: vscode.Terminal; pty: SessionTerminal }>();
  private readonly closeListener = vscode.window.onDidCloseTerminal((terminal) => {
    for (const [key, entry] of this.open) {
      if (entry.terminal !== terminal) continue;
      this.open.delete(key);
      entry.pty.dispose();
      return;
    }
  });

  constructor(private readonly clientOf: () => Promise<FrontendClient>) {}

  async show(sessionId: string, terminal: TerminalInfo): Promise<void> {
    const key = `${sessionId}:${terminal.sessionId}`;
    const existing = this.open.get(key);
    if (existing) {
      existing.terminal.show();
      return;
    }
    const client = await this.clientOf();
    const pty = new SessionTerminal(
      client,
      sessionId,
      terminal.sessionId,
      `Maieutics ${terminal.kind} ${terminal.sessionId.slice(-8)}`,
    );
    const created = vscode.window.createTerminal({
      name: `Maieutics ${terminal.kind} ${terminal.sessionId.slice(-8)}`,
      pty,
      isTransient: true,
    });
    created.show();
    this.open.set(key, { terminal: created, pty });
  }

  dispose(): void {
    this.closeListener.dispose();
    for (const entry of this.open.values()) entry.terminal.dispose();
    this.open.clear();
  }
}

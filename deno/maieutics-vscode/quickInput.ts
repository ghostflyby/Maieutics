import * as vscode from "vscode";

interface Ticket {
  priority: boolean;
  paused: boolean;
  preempted: boolean;
  scope?: string;
  input: vscode.QuickInput;
  hiddenNotice?: vscode.Disposable;
  cancel(): void;
}
export interface InputPriority {
  priority?: boolean;
  pendingOnHide?: boolean;
  cancelButton?: boolean;
  signal?: AbortSignal;
  scope?: string;
  onChange?: (value: string) => void;
}

/** One extension window owns all Quick Inputs. Hiding pending Agent input never submits an answer. */
export class QuickInputCoordinator implements vscode.Disposable {
  private readonly tickets: Ticket[] = [];
  private readonly changeEmitter = new vscode.EventEmitter<void>();
  private active: Ticket | undefined;
  private closed = false;
  readonly onDidChange = this.changeEmitter.event;
  get pending(): number {
    return this.tickets.filter((ticket) => ticket.priority).length;
  }
  get activeCount(): number {
    return this.tickets.filter((ticket) => !ticket.paused).length;
  }
  hasPaused(scope: string): boolean {
    return this.tickets.some((item) => item.priority && item.paused && item.scope === scope);
  }
  reopen(scope?: string): void {
    const ticket = this.tickets.find((item) =>
      item.priority && item.paused && (scope === undefined || item.scope === scope)
    );
    if (ticket) {
      ticket.paused = false;
      this.changeEmitter.fire();
      this.schedule();
    }
  }
  pick<T extends vscode.QuickPickItem>(
    items: readonly T[],
    options: vscode.QuickPickOptions = {},
    token?: vscode.CancellationToken,
    priority: InputPriority = {},
  ): Promise<T | undefined> {
    const input = vscode.window.createQuickPick<T>();
    input.items = items;
    input.title = options.title;
    input.placeholder = options.placeHolder;
    input.ignoreFocusOut = options.ignoreFocusOut ?? true;
    input.matchOnDescription = options.matchOnDescription ?? true;
    input.matchOnDetail = options.matchOnDetail ?? true;
    return this.own(
      input,
      () => input.selectedItems[0],
      input.onDidAccept,
      token,
      priority,
      undefined,
      () => input.selectedItems.length > 0,
    );
  }
  input(
    options: vscode.InputBoxOptions = {},
    token?: vscode.CancellationToken,
    priority: InputPriority = {},
  ): Promise<string | undefined> {
    const input = vscode.window.createInputBox();
    input.title = options.title;
    input.prompt = options.prompt;
    input.placeholder = options.placeHolder;
    input.value = options.value ?? "";
    input.password = options.password ?? false;
    input.ignoreFocusOut = options.ignoreFocusOut ?? true;
    return this.own(
      input,
      () => input.value,
      input.onDidAccept,
      token,
      priority,
      options.validateInput,
    );
  }
  private own<T>(
    input: vscode.InputBox | vscode.QuickPick<vscode.QuickPickItem>,
    value: () => T,
    accepted: vscode.Event<void>,
    token: vscode.CancellationToken | undefined,
    priority: InputPriority,
    validate?: vscode.InputBoxOptions["validateInput"],
    canAccept?: () => boolean,
  ): Promise<T | undefined> {
    if (this.tickets.length >= 64) {
      input.dispose();
      return Promise.reject(new Error("Quick Input capacity exceeded"));
    }
    if (this.closed || priority.signal?.aborted || token?.isCancellationRequested) {
      input.dispose();
      return Promise.reject(new DOMException("Input retired", "AbortError"));
    }
    return new Promise<T | undefined>((resolve, reject) => {
      const listeners: vscode.Disposable[] = [];
      let settled = false;
      const finish = (result: T | undefined, error?: unknown) => {
        if (settled) return;
        settled = true;
        const index = this.tickets.indexOf(ticket);
        if (index >= 0) this.tickets.splice(index, 1);
        if (this.active === ticket) this.active = undefined;
        ticket.hiddenNotice?.dispose();
        priority.signal?.removeEventListener("abort", abort);
        for (const listener of listeners) listener.dispose();
        input.dispose();
        error ? reject(error) : resolve(result);
        this.changeEmitter.fire();
        this.schedule();
      };
      const abort = () => finish(undefined, new DOMException("Input retired", "AbortError"));
      if (priority.cancelButton) {
        const cancel = {
          iconPath: new vscode.ThemeIcon("close"),
          tooltip: vscode.l10n.t("Cancel request"),
        };
        input.buttons = [...input.buttons, cancel];
        listeners.push(input.onDidTriggerButton((button) => {
          if (button === cancel) finish(undefined);
        }));
      }
      const ticket: Ticket = {
        priority: priority.priority ?? false,
        paused: false,
        preempted: false,
        scope: priority.scope,
        input,
        cancel: () => finish(undefined, new DOMException("Input owner disposed", "AbortError")),
      };
      if (validate || priority.onChange) {
        listeners.push((input as vscode.InputBox).onDidChangeValue((nextValue) => {
          if (validate) (input as vscode.InputBox).validationMessage = undefined;
          priority.onChange?.(nextValue);
        }));
      }
      listeners.push(accepted(async () => {
        if (canAccept && !canAccept()) return;
        const result = value();
        if (validate && typeof result === "string") {
          try {
            const message = await validate(result);
            if (settled) return;
            if (message) {
              (input as vscode.InputBox).validationMessage = message;
              return;
            }
          } catch (error) {
            finish(undefined, error);
            return;
          }
        }
        finish(result);
      }));
      listeners.push(input.onDidHide(() => {
        if (settled) return;
        if (ticket.preempted) {
          ticket.preempted = false;
          return;
        }
        if (priority.pendingOnHide) {
          ticket.paused = true;
          if (this.active === ticket) this.active = undefined;
          ticket.hiddenNotice?.dispose();
          ticket.hiddenNotice = vscode.window.setStatusBarMessage(
            vscode.l10n.t(
              "Maieutics: Input is still pending. Use Maieutics: Reopen Pending Input to resume.",
            ),
            8000,
          );
          this.changeEmitter.fire();
          this.schedule();
        } else finish(undefined);
      }));
      if (token) listeners.push(token.onCancellationRequested(abort));
      priority.signal?.addEventListener("abort", abort, { once: true });
      this.tickets.push(ticket);
      this.changeEmitter.fire();
      this.schedule();
    });
  }
  private schedule(): void {
    if (this.closed) return;
    const next = this.tickets.find((item) => !item.paused && item.priority) ??
      this.tickets.find((item) => !item.paused);
    if (!next || next === this.active) return;
    if (this.active) {
      if (!next.priority || this.active.priority) return;
      this.active.preempted = true;
      this.active.input.hide();
    }
    this.active = next;
    next.preempted = false;
    next.hiddenNotice?.dispose();
    next.hiddenNotice = undefined;
    next.input.show();
  }
  dispose(): void {
    if (this.closed) return;
    this.closed = true;
    for (const ticket of [...this.tickets]) ticket.cancel();
    this.changeEmitter.dispose();
  }
}

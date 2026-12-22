import type {
  HistoryHit,
  HistoryLocation,
  HistoryPage,
  HistorySearchPage,
} from "./frontendConversation.ts";
import {
  type CellSnapshot,
  emptyNotebook,
  parseNotebook,
  serializeNotebook,
} from "./notebookFormat.ts";
import { transcriptOutput } from "./transcriptView.ts";
import {
  MaximumSnapshotEntries,
  SnapshotConversation,
  SnapshotEntryCapacityError,
} from "./snapshotConversation.ts";
import type { TranscriptTurn } from "./frontendProtocol.ts";

export const MaximumPortableHistoryBytes = 8 * 1024 * 1024;
export const MaximumPortableHistoryTurns = 10_000;
export type HistoryReader = <T>(path: string, signal: AbortSignal) => Promise<T>;
const encoder = new TextEncoder();

export function readSearch(
  read: HistoryReader,
  sessionId: string,
  query: string,
  signal: AbortSignal,
  cursor?: string,
): Promise<HistorySearchPage> {
  const params = new URLSearchParams({ q: query, limit: "16" });
  if (cursor) params.set("cursor", cursor);
  return read(`/v1/agent/sessions/${encodeURIComponent(sessionId)}/search?${params}`, signal);
}

export function accumulateHistorySearchIncomplete(
  previous: boolean,
  page: HistorySearchPage,
): boolean {
  return previous || page.incomplete === true;
}

export function mergeHistorySearchPage(
  previous: HistorySearchPage | undefined,
  page: HistorySearchPage,
  maximumHits?: number,
): HistorySearchPage {
  const hits = previous ? [...previous.hits, ...page.hits] : page.hits;
  return {
    ...page,
    hits: maximumHits === undefined ? hits : hits.slice(-maximumHits),
    incomplete: accumulateHistorySearchIncomplete(previous?.incomplete === true, page),
  };
}

export function locateHit(
  read: HistoryReader,
  sessionId: string,
  hit: HistoryHit,
  signal: AbortSignal,
): Promise<HistoryLocation> {
  const params = new URLSearchParams({
    runId: hit.runId,
    messageIndex: String(hit.messageIndex),
    q: hit.query,
    occurrence: String(hit.occurrence),
    occurrences: String(hit.occurrenceCount),
  });
  return read(`/v1/agent/sessions/${encodeURIComponent(sessionId)}/view/locate?${params}`, signal);
}

interface ExportSummary {
  coverage: HistoryPage["coverage"];
  turns: number;
  omittedObjects: number;
  liveOnlyOmitted: true;
}

export class HistoryExportCapacityError extends Error {
  constructor() {
    super("The export exceeds offline reader limits. Select a smaller range of committed turns.");
  }
}

/** Reuse the portable reader and snapshot renderer with original input and expanded parts kept separate. */
export async function exportHistory(
  read: HistoryReader,
  sessionId: string,
  signal: AbortSignal,
  range?: { start: number; count?: number },
): Promise<{ bytes: Uint8Array; summary: ExportSummary }> {
  if (
    range && (!Number.isSafeInteger(range.start) || range.start < 0 ||
      (range.count !== undefined && (!Number.isSafeInteger(range.count) || range.count < 1 ||
        range.count > MaximumPortableHistoryTurns)))
  ) {
    throw new Error("Invalid export range");
  }
  const notebook = emptyNotebook();
  notebook.session = { serverSessionId: sessionId };
  notebook.cells = [];
  const objects = new Set<string>();
  let cursor: string | undefined,
    coverage: HistoryPage["coverage"] | undefined,
    total: number | undefined;
  let offset = range?.start ?? 0, bytesUsed = 0;
  do {
    signal.throwIfAborted();
    const params = new URLSearchParams({ limit: "8" });
    if (cursor) params.set("cursor", cursor);
    else if (offset) params.set("start", String(offset));
    const page = await read<HistoryPage>(
      `/v1/agent/sessions/${encodeURIComponent(sessionId)}/history?${params}`,
      signal,
    );
    signal.throwIfAborted();
    coverage ??= page.coverage;
    total ??= page.total;
    if (
      page.coverage !== coverage || page.total !== total || page.offset !== offset ||
      (page.cursor && (page.cursor === cursor || page.turns.length === 0))
    ) throw new Error("history_snapshot_changed");
    if (range?.count === undefined && total - (range?.start ?? 0) > MaximumPortableHistoryTurns) {
      throw new HistoryExportCapacityError();
    }
    for (const turn of page.turns) {
      if (range && notebook.cells.length === range.count) break;
      const cell = materialize(turn, objects);
      bytesUsed += encoder.encode(JSON.stringify(cell)).length;
      if (bytesUsed > MaximumPortableHistoryBytes) throw new HistoryExportCapacityError();
      notebook.cells.push(cell);
    }
    offset += page.turns.length;
    cursor = page.cursor;
  } while (cursor && (range?.count === undefined || notebook.cells.length < range.count));
  const bytes = serializeNotebook(notebook);
  if (
    bytes.length > MaximumPortableHistoryBytes ||
    notebook.cells.length > MaximumPortableHistoryTurns
  ) {
    throw new HistoryExportCapacityError();
  }
  const reopened = parseNotebook(bytes);
  if (reopened.cells.length !== notebook.cells.length) throw new Error("invalid_export");
  try {
    if (new SnapshotConversation(sessionId, reopened).page(0, 1).total > MaximumSnapshotEntries) {
      throw new HistoryExportCapacityError();
    }
  } catch (error) {
    if (error instanceof SnapshotEntryCapacityError) throw new HistoryExportCapacityError();
    throw error;
  }
  return {
    bytes,
    summary: {
      coverage: coverage ?? "retained",
      turns: notebook.cells.length,
      omittedObjects: objects.size,
      liveOnlyOmitted: true,
    },
  };
}

function materialize(turn: TranscriptTurn, objects: Set<string>): CellSnapshot {
  for (const context of turn.authoredInput?.context ?? []) {
    if (context.kind === "object") objects.add(context.sha256);
  }
  for (const message of turn.messages) {
    for (const part of message.parts) {
      if (part.kind !== "data" || !part.value || typeof part.value !== "object") continue;
      const object = part.value as { sha256?: unknown };
      if (typeof object.sha256 === "string" && /^[a-f0-9]{64}$/.test(object.sha256)) {
        objects.add(object.sha256);
      }
    }
  }
  const text = turn.authoredInput?.text ??
    (turn.messages[0]?.parts ?? []).filter((part) => part.kind === "text")
      .map((part) => part.text ?? "").join("\n");
  return {
    kind: "agent",
    text,
    turn: { runId: turn.runId, input: text },
    output: {
      ...transcriptOutput(turn),
      ...(turn.model ? { model: turn.model } : {}),
    },
    recorded: { authoredInput: turn.authoredInput, messages: turn.messages },
  };
}

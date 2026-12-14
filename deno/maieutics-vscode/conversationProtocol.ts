export type {
  ViewChange,
  ViewContent,
  ViewEntry,
  ViewFrame,
  ViewPage,
} from "../maieutics-frontend/frontendConversation.ts";

export interface ViewAddress {
  version: 1;
  sessionId: string;
  viewId: string;
  generation: string;
}
export interface ViewRequest extends ViewAddress {
  id: number;
  method:
    | "presentation"
    | "ready"
    | "page"
    | "content"
    | "submit"
    | "cancel"
    | "copy"
    | "draft"
    | "context"
    | "pluginViews"
    | "pluginView"
    | "pluginPage"
    | "catalog"
    | "selectPrompt"
    | "upload"
    | "prepareUpload"
    | "uploadUri"
    | "complete"
    | "queue"
    | "reopenInput"
    | "branch"
    | "switchBranch"
    | "continueTurn"
    | "profile"
    | "search"
    | "exportHistory"
    | "fileChanges"
    | "checkpoints"
    | "abort"
    | "reload";
  params?: Record<string, unknown>;
}
export interface ViewResponse extends ViewAddress {
  id: number;
  result?: unknown;
  error?: { code: string; message: string; status?: number };
}
export interface ViewEvent extends ViewAddress {
  event:
    | "plugin"
    | "frame"
    | "draft"
    | "failure"
    | "presentation"
    | "profile"
    | "context"
    | "usage"
    | "plan";
  value: unknown;
}

/** Bounds and addresses are checked before any host capability is dispatched. */
export function readViewRequest(value: unknown, address: ViewAddress): ViewRequest | undefined {
  if (!value || typeof value !== "object") return;
  const request = value as Partial<ViewRequest>;
  if (
    request.version !== 1 || request.sessionId !== address.sessionId ||
    request.viewId !== address.viewId || request.generation !== address.generation ||
    !Number.isSafeInteger(request.id) || (request.id ?? 0) < 1 ||
    ![
      "presentation",
      "ready",
      "page",
      "content",
      "submit",
      "cancel",
      "copy",
      "draft",
      "context",
      "pluginViews",
      "pluginView",
      "pluginPage",
      "catalog",
      "selectPrompt",
      "upload",
      "prepareUpload",
      "uploadUri",
      "complete",
      "queue",
      "reopenInput",
      "branch",
      "switchBranch",
      "continueTurn",
      "profile",
      "search",
      "exportHistory",
      "fileChanges",
      "checkpoints",
      "abort",
      "reload",
    ].includes(
      request.method ?? "",
    ) ||
    (request.params !== undefined &&
      (typeof request.params !== "object" || request.params === null ||
        Array.isArray(request.params)))
  ) return;
  return request as ViewRequest;
}

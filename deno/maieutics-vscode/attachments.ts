import * as vscode from "vscode";
import type { FrontendClient } from "./client.ts";
import type { InputContext } from "../maieutics-frontend/frontendInput.ts";

/** Read only an explicitly selected filesystem resource and retain its image declaration. */
export async function uploadAttachment(
  client: FrontendClient,
  sessionId: string,
  uri: vscode.Uri,
  signal: AbortSignal,
): Promise<InputContext> {
  if ((await vscode.workspace.fs.stat(uri)).size > 24 * 1024 * 1024) {
    throw new Error("File exceeds 24 MiB.");
  }
  const bytes = await vscode.workspace.fs.readFile(uri);
  signal.throwIfAborted();
  if (bytes.length > 24 * 1024 * 1024) throw new Error("File exceeds 24 MiB.");
  const object = await client.uploadObject(sessionId, bytes, signal);
  return {
    kind: "object",
    sha256: object.sha256,
    mediaType: attachmentMediaType(uri.path),
    name: uri.path.split("/").pop() ?? "file",
  };
}

/** File dialogs do not supply a MIME type; preserve the supported image extensions. */
function attachmentMediaType(path: string): string {
  switch (path.split(".").pop()?.toLowerCase()) {
    case "png":
      return "image/png";
    case "jpg":
    case "jpeg":
      return "image/jpeg";
    case "gif":
      return "image/gif";
    case "webp":
      return "image/webp";
    default:
      return "application/octet-stream";
  }
}

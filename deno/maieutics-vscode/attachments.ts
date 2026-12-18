import * as vscode from "vscode";
import type { FrontendClient } from "./client.ts";
import type { InputContext } from "../maieutics-frontend/frontendInput.ts";

export const MaximumAttachmentBytes = 24 * 1024 * 1024;

/** Read only an explicitly selected filesystem resource and retain its image declaration. */
export async function uploadAttachment(
  client: FrontendClient,
  sessionId: string,
  uri: vscode.Uri,
  signal: AbortSignal,
): Promise<InputContext> {
  const stat = await vscode.workspace.fs.stat(uri);
  if ((stat.type & vscode.FileType.Directory) !== 0) {
    throw new Error("Directories cannot be attached.");
  }
  if (stat.size > MaximumAttachmentBytes) {
    throw new Error("File exceeds 24 MiB.");
  }
  const bytes = await vscode.workspace.fs.readFile(uri);
  signal.throwIfAborted();
  return await uploadAttachmentStream(
    client,
    sessionId,
    uri.path.split("/").pop() ?? "file",
    attachmentMediaType(uri.path),
    bytes,
    signal,
  );
}

/** Upload raw file bytes or a bounded binary stream into the session object store. */
export async function uploadAttachmentStream(
  client: FrontendClient,
  sessionId: string,
  name: string,
  mediaType: string | undefined,
  payload: Uint8Array | ReadableStream<Uint8Array>,
  signal: AbortSignal,
): Promise<InputContext> {
  if (payload instanceof Uint8Array && payload.length > MaximumAttachmentBytes) {
    throw new Error("File exceeds 24 MiB.");
  }
  const object = await client.uploadObject(sessionId, payload, signal);
  return { kind: "object", sha256: object.sha256, ...attachmentMetadata(name, mediaType) };
}

export function attachmentMetadata(name: string, mediaType?: string) {
  const safeName = name.split(/[/\\]/).pop() || "file";
  const resolvedType = mediaType &&
      /^[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*\/[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*$/.test(mediaType)
    ? mediaType
    : attachmentMediaType(safeName);
  return {
    mediaType: resolvedType,
    name: safeName,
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

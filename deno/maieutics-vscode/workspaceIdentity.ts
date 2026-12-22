import { createHash } from "node:crypto";

/** Editor workspace identity and label sent when a session is created. */
export interface WorkspaceAssociation {
  id: string;
  label: string;
}

/** The URI fields needed to identify a workspace without depending on VS Code. */
export interface WorkspaceUriLike {
  scheme: string;
  authority: string;
  path: string;
  query?: string;
  fragment?: string;
}

export interface WorkspaceFolderLike {
  uri: WorkspaceUriLike;
  name?: string;
}

export interface WorkspaceLike {
  workspaceFile?: WorkspaceUriLike;
  workspaceFolders?: readonly WorkspaceFolderLike[];
  name?: string;
}

function nonEmpty(value: string | undefined): string | undefined {
  const trimmed = value?.trim();
  return trimmed ? trimmed : undefined;
}

function baseName(path: string): string | undefined {
  const trimmed = path.replace(/[\\/]+$/, "");
  const segment = trimmed.split(/[\\/]/).pop();
  if (!segment) return undefined;
  try {
    return nonEmpty(decodeURIComponent(segment));
  } catch {
    return nonEmpty(segment);
  }
}

function boundedLabel(label: string): string {
  return label.length <= 200 ? label : label.slice(0, 200);
}

function digestIdentity(value: string): string {
  return createHash("sha256").update(value, "utf8").digest("hex");
}

/**
 * Serializes one workspace URI for identity comparison. Scheme and authority use their
 * case-insensitive spelling, authority userinfo is omitted, and only the local file provider
 * folds paths on case-insensitive hosts. Query and fragment stay in this preimage only so
 * callers can hash them; do not persist the return value directly.
 */
export function canonicalWorkspaceUri(
  uri: WorkspaceUriLike,
  caseInsensitivePaths: boolean,
): string {
  const scheme = uri.scheme.toLowerCase();
  let authority = uri.authority;
  const credentials = authority.lastIndexOf("@");
  if (credentials >= 0) authority = authority.slice(credentials + 1);
  authority = authority.toLowerCase();
  const path = scheme === "file" && caseInsensitivePaths ? uri.path.toLowerCase() : uri.path;
  let result = `${scheme}:`;
  if (authority.length > 0) result += `//${authority}`;
  else if (path.startsWith("/")) result += "//";
  result += path;
  if (uri.query) result += `?${uri.query}`;
  if (uri.fragment) result += `#${uri.fragment}`;
  return result;
}

function identityForUri(uri: WorkspaceUriLike, caseInsensitivePaths: boolean): string {
  const canonical = canonicalWorkspaceUri(uri, caseInsensitivePaths);
  if ((uri.query?.length ?? 0) > 0 || (uri.fragment?.length ?? 0) > 0) {
    return `workspace-sha256:${digestIdentity(canonical)}`;
  }
  return canonical;
}

/**
 * Resolves the current editor workspace association. Saved workspace files keep their own
 * identity across folder changes; untitled multi-root windows use a sorted distinct set of
 * their folder URIs. URI query and fragment data and multi-root folder sets are reduced to
 * fixed-length SHA-256 identities before persistence; empty windows have no association.
 */
export function editorWorkspaceAssociation(
  workspace: WorkspaceLike,
  caseInsensitivePaths: boolean,
  fallbackLabel = "Workspace",
): WorkspaceAssociation | undefined {
  const suppliedName = nonEmpty(workspace.name);
  const workspaceFile = workspace.workspaceFile;
  if (workspaceFile && workspaceFile.scheme.toLowerCase() !== "untitled") {
    const path = workspaceFile.path;
    const fileLabel = baseName(path)?.replace(/\.code-workspace$/i, "");
    const label = suppliedName ?? nonEmpty(fileLabel) ?? fallbackLabel;
    return {
      id: identityForUri(workspaceFile, caseInsensitivePaths),
      label: boundedLabel(label),
    };
  }

  const folders = workspace.workspaceFolders ?? [];
  if (folders.length === 0) return undefined;
  if (folders.length === 1) {
    const folder = folders[0];
    const label = suppliedName ?? nonEmpty(folder.name) ?? baseName(folder.uri.path) ??
      fallbackLabel;
    return {
      id: identityForUri(folder.uri, caseInsensitivePaths),
      label: boundedLabel(label),
    };
  }

  const uris = [
    ...new Set(folders.map((folder) => canonicalWorkspaceUri(folder.uri, caseInsensitivePaths))),
  ].sort();
  return {
    id: `workspace-set-sha256:${digestIdentity(JSON.stringify(uris))}`,
    label: boundedLabel(suppliedName ?? fallbackLabel),
  };
}

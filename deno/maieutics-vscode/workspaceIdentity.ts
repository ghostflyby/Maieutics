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

/**
 * Serializes one workspace URI for identity comparison. Scheme and authority use their
 * case-insensitive spelling, authority userinfo is omitted, and provider paths are folded
 * only when the host filesystem is case-insensitive.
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
  const path = caseInsensitivePaths ? uri.path.toLowerCase() : uri.path;
  let result = `${scheme}:`;
  if (authority.length > 0) result += `//${authority}`;
  else if (path.startsWith("/")) result += "//";
  result += path;
  if (uri.query) result += `?${uri.query}`;
  if (uri.fragment) result += `#${uri.fragment}`;
  return result;
}

/**
 * Resolves the current editor workspace association. Saved workspace files keep their own
 * identity across folder changes; untitled multi-root windows use a sorted distinct set of
 * their folder URIs; empty windows have no association.
 */
export function editorWorkspaceAssociation(
  workspace: WorkspaceLike,
  caseInsensitivePaths: boolean,
): WorkspaceAssociation | undefined {
  const suppliedName = nonEmpty(workspace.name);
  const workspaceFile = workspace.workspaceFile;
  if (workspaceFile && workspaceFile.scheme.toLowerCase() !== "untitled") {
    const path = workspaceFile.path;
    const fileLabel = baseName(path)?.replace(/\.code-workspace$/i, "");
    const label = suppliedName ?? nonEmpty(fileLabel) ?? "Workspace";
    return {
      id: canonicalWorkspaceUri(workspaceFile, caseInsensitivePaths),
      label: boundedLabel(label),
    };
  }

  const folders = workspace.workspaceFolders ?? [];
  if (folders.length === 0) return undefined;
  if (folders.length === 1) {
    const folder = folders[0];
    const label = suppliedName ?? nonEmpty(folder.name) ?? baseName(folder.uri.path) ?? "Workspace";
    return {
      id: canonicalWorkspaceUri(folder.uri, caseInsensitivePaths),
      label: boundedLabel(label),
    };
  }

  const uris = [
    ...new Set(folders.map((folder) => canonicalWorkspaceUri(folder.uri, caseInsensitivePaths))),
  ].sort();
  return {
    id: `workspace-set:${JSON.stringify(uris)}`,
    label: boundedLabel(suppliedName ?? "Workspace"),
  };
}

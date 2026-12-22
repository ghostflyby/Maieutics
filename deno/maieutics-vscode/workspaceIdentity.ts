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

const MaxWorkspaceIdentityLength = 2048;

const credentialParameterNames = new Set([
  "auth",
  "authorization",
  "code",
  "credential",
  "credentials",
  "expires",
  "expiry",
  "key",
  "nonce",
  "password",
  "passwd",
  "pwd",
  "secret",
  "session",
  "sessionid",
  "sig",
  "signature",
  "state",
  "ticket",
  "token",
]);

const credentialParameterSegments = new Set([
  "auth",
  "authorization",
  "credential",
  "credentials",
  "key",
  "nonce",
  "password",
  "passwd",
  "pwd",
  "secret",
  "session",
  "sessionid",
  "sig",
  "signature",
  "ticket",
  "token",
]);

function isCredentialParameter(name: string): boolean {
  const normalized = name.toLowerCase();
  if (
    normalized.startsWith("x-amz-") || normalized.startsWith("x-goog-") ||
    normalized.startsWith("x-ms-") || normalized.startsWith("expires") ||
    normalized.startsWith("expiry") || normalized.startsWith("issued")
  ) return true;
  if (credentialParameterNames.has(normalized)) return true;
  const segments = normalized.split(/[^a-z0-9]+/).filter(Boolean);
  return segments.some((segment) =>
    credentialParameterSegments.has(segment) ||
    segment.endsWith("token") ||
    segment.endsWith("secret") ||
    segment.endsWith("password") ||
    segment.endsWith("signature") ||
    segment.endsWith("credential") ||
    segment.endsWith("session") ||
    segment.endsWith("apikey")
  );
}

function compareStrings(left: string, right: string): number {
  return left < right ? -1 : left > right ? 1 : 0;
}

function canonicalParameters(value: string | undefined, fragment: boolean): string {
  if (!value) return "";
  if (fragment && !value.includes("=") && !value.includes("&")) return value;
  const parameters = [...new URLSearchParams(value)]
    .filter(([name]) => !isCredentialParameter(name))
    .sort(([leftName, leftValue], [rightName, rightValue]) =>
      compareStrings(leftName, rightName) || compareStrings(leftValue, rightValue)
    );
  const canonical = new URLSearchParams();
  for (const [name, parameterValue] of parameters) canonical.append(name, parameterValue);
  return canonical.toString();
}

type CanonicalWorkspaceUri = [
  scheme: string,
  authority: string,
  path: string,
  query: string,
  fragment: string,
];

function canonicalUriFields(
  uri: WorkspaceUriLike,
  caseInsensitivePaths: boolean,
): CanonicalWorkspaceUri {
  const scheme = uri.scheme.toLowerCase();
  let authority = uri.authority;
  const credentials = authority.lastIndexOf("@");
  if (credentials >= 0) authority = authority.slice(credentials + 1);
  authority = authority.toLowerCase();
  const path = scheme === "file" && caseInsensitivePaths ? uri.path.toLowerCase() : uri.path;
  return [
    scheme,
    authority,
    path,
    canonicalParameters(uri.query, false),
    canonicalParameters(uri.fragment, true),
  ];
}

function readableWorkspaceUri(
  [scheme, authority, path]: CanonicalWorkspaceUri,
): string {
  let result = `${scheme}:`;
  if (authority.length > 0) {
    result += `//${authority}`;
    if (path.length > 0 && !path.startsWith("/")) result += "/";
  } else if (path.startsWith("/")) {
    result += "//";
  }
  result += path;
  return result;
}

function identityForUri(uri: WorkspaceUriLike, caseInsensitivePaths: boolean): string {
  const fields = canonicalUriFields(uri, caseInsensitivePaths);
  const readable = readableWorkspaceUri(fields);
  if (fields[3].length > 0 || fields[4].length > 0) {
    return `workspace-sha256:${digestIdentity(JSON.stringify(fields))}`;
  }
  if (readable.length > MaxWorkspaceIdentityLength) {
    return `workspace-sha256:${digestIdentity(JSON.stringify(fields))}`;
  }
  return readable;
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
    ...new Set(
      folders.map((folder) => JSON.stringify(canonicalUriFields(folder.uri, caseInsensitivePaths))),
    ),
  ].sort();
  return {
    id: `workspace-set-sha256:${digestIdentity(JSON.stringify(uris))}`,
    label: boundedLabel(suppliedName ?? fallbackLabel),
  };
}

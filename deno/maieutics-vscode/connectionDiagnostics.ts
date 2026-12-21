/** Connection lifecycle phase shown by the window status item and details picker. */
export type ConnectionPhase = "disconnected" | "connecting" | "connected" | "failed";

/** Whether the connection owns a launched kernel or attaches to an external one. */
export type ConnectionMode = "launch" | "attach";

/** Last registration outcome of one editor workspace folder. */
export type ProjectRegistrationState = "registered" | "pending" | "failed" | "unsupported";

/** Registration outcome and sanitized display identity for one editor folder. */
export interface ProjectFolderStatus {
  name: string;
  uri: string;
  scheme: string;
  state: ProjectRegistrationState;
  error?: string;
}

/** Connection details shared by the status bar item and its native picker. */
export interface ConnectionDiagnostics {
  phase: ConnectionPhase;
  mode?: ConnectionMode;
  agentHome?: string;
  error?: string;
  folders: readonly ProjectFolderStatus[];
}

/** Native picker entries for connection details and actions. */
export interface ConnectionPickerItem {
  label: string;
  description?: string;
  detail?: string;
  action?: "reconnect" | "showOutput" | "openSettings";
}

const sensitiveKey =
  "token|access_?token|id_?token|refresh_?token|auth(?:orization)?|secret|client_?secret|password|passwd|api_?key|key|signature|sig";

const queryPattern = new RegExp(`([?&](?:${sensitiveKey})=)[^&#\\s]*`, "gi");
const fieldPattern = new RegExp(
  `(["']?\\b(?:${sensitiveKey})\\b["']?\\s*[:=]\\s*)("[^"]*"|'[^']*'|[^\\s,;}&]+)`,
  "gi",
);

/** Removes credentials, discovery secrets, and bearer tokens from diagnostic text. */
export function sanitizeDiagnostic(value: string): string {
  return value
    .replace(/\bBearer\s+[^\s"',;)}\]]+/gi, "Bearer [redacted]")
    .replace(/\bBasic\s+[A-Za-z0-9+/=]+/gi, "Basic [redacted]")
    .replace(/([a-z][a-z0-9+.-]*:\/\/)[^/\s@]+@/gi, "$1")
    .replace(queryPattern, "$1[redacted]")
    .replace(fieldPattern, "$1[redacted]");
}

/** Formats a workspace URI without credentials, sensitive query values, or fragments. */
export function displayWorkspaceUri(value: string): string {
  try {
    const parsed = new URL(value);
    parsed.username = "";
    parsed.password = "";
    parsed.hash = "";
    const names = [...new Set(parsed.searchParams.keys())];
    for (const name of names) {
      if (new RegExp(`^(?:${sensitiveKey})$`, "i").test(name)) {
        parsed.searchParams.set(name, "[redacted]");
      }
    }
    return parsed.toString();
  } catch {
    return sanitizeDiagnostic(value.replace(/#.*$/, ""));
  }
}

function folderDescription(folder: ProjectFolderStatus): string {
  switch (folder.state) {
    case "registered":
      return "Registered";
    case "pending":
      return "Pending registration";
    case "failed":
      return "Registration failed";
    case "unsupported":
      return "Unsupported (not registered)";
  }
}

function phaseDescription(snapshot: ConnectionDiagnostics): string {
  switch (snapshot.phase) {
    case "disconnected":
      return "Disconnected";
    case "connecting":
      return "Connecting";
    case "connected":
      return "Connected";
    case "failed":
      return snapshot.error ? `Failed: ${sanitizeDiagnostic(snapshot.error)}` : "Failed";
  }
}

function modeDescription(mode: ConnectionMode | undefined): string {
  if (mode === "attach") return "Attached external kernel";
  if (mode === "launch") return "Launched kernel";
  return "Unavailable";
}

/** Builds the one status item presentation for the current connection state. */
export function connectionStatusBar(
  snapshot: ConnectionDiagnostics,
): { text: string; tooltip: string } {
  const failed = snapshot.folders.filter((folder) => folder.state === "failed").length;
  const skipped = snapshot.folders.filter((folder) => folder.state === "unsupported").length;
  const mode = modeDescription(snapshot.mode);
  const folderNotes = [
    failed ? `${failed} editor folder${failed === 1 ? "" : "s"} failed to register.` : undefined,
    skipped
      ? `${skipped} non-file editor folder${skipped === 1 ? " was" : "s were"} skipped.`
      : undefined,
  ].filter((note): note is string => note !== undefined);
  switch (snapshot.phase) {
    case "disconnected":
      return {
        text: "$(plug) Maieutics: Disconnected",
        tooltip: `${mode}. Maieutics is disconnected. Click for connection details.`,
      };
    case "connecting":
      return {
        text: "$(sync~spin) Maieutics: Connecting",
        tooltip: `${mode}. Connecting… Click for connection details.`,
      };
    case "connected":
      return {
        text: failed ? "$(plug) Maieutics: Connected $(warning)" : "$(plug) Maieutics: Connected",
        tooltip: [`${mode}. Connected.`, ...folderNotes, "Click for connection details."].join(
          " ",
        ),
      };
    case "failed":
      return {
        text: "$(warning) Maieutics: Connection failed",
        tooltip: [
          `${mode}.`,
          `Connection failed${snapshot.error ? `: ${sanitizeDiagnostic(snapshot.error)}` : "."}`,
          ...folderNotes,
          "Click for details and retry.",
        ].join(" "),
      };
  }
}

/** Builds the native connection details picker with its retry and navigation actions. */
export function connectionPickerItems(
  snapshot: ConnectionDiagnostics,
): ConnectionPickerItem[] {
  const items: ConnectionPickerItem[] = [
    { label: "Status", description: phaseDescription(snapshot) },
    { label: "Mode", description: modeDescription(snapshot.mode) },
    { label: "Agent home", description: snapshot.agentHome ?? "Unavailable" },
  ];
  if (snapshot.error) {
    items.push({ label: "Last error", description: sanitizeDiagnostic(snapshot.error) });
  }
  if (snapshot.folders.length === 0) {
    items.push({ label: "Editor folders", description: "None" });
  } else {
    for (const folder of snapshot.folders) {
      const uri = displayWorkspaceUri(folder.uri);
      items.push({
        label: folder.name,
        description: folderDescription(folder),
        detail: folder.error
          ? `${uri} — ${sanitizeDiagnostic(folder.error)}`
          : folder.state === "unsupported"
          ? `${uri} — only file workspace folders are registered`
          : uri,
      });
    }
  }
  items.push(
    {
      label: "Reconnect",
      description: "Retry the connection and project registration",
      action: "reconnect",
    },
    {
      label: "Show Output",
      description: "Open the Maieutics output channel",
      action: "showOutput",
    },
    {
      label: "Open Settings",
      description: "Open Maieutics settings",
      action: "openSettings",
    },
  );
  return items;
}

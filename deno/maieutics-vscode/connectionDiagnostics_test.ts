/// <reference lib="deno.ns" />
import { assert, assertEquals } from "@std/assert";
import {
  type ConnectionDiagnostics,
  connectionPickerItems,
  connectionStatusBar,
  displayWorkspaceUri,
  sanitizeDiagnostic,
} from "./connectionDiagnostics.ts";

const snapshot: ConnectionDiagnostics = {
  phase: "connected",
  mode: "attach",
  agentHome: "/home/agent",
  folders: [
    {
      name: "project",
      uri: "file:///projects/project",
      scheme: "file",
      state: "registered",
    },
    {
      name: "remote",
      uri: "vscode-remote://ssh-remote+host/work",
      scheme: "vscode-remote",
      state: "unsupported",
    },
  ],
};

Deno.test("connection diagnostics sanitize credentials, discovery secrets, and bearer tokens", () => {
  const sanitized = sanitizeDiagnostic(
    'Bearer abc.def failed at https://user:pass@example.test/x?token=secret&ok=1 with {"token":"discovery"} Authorization: Basic dXNlcjpwYXNz password=pass',
  );
  assert(!sanitized.includes("abc.def"));
  assert(!sanitized.includes("user:pass"));
  assert(!sanitized.includes("secret"));
  assert(!sanitized.includes("discovery"));
  assert(!sanitized.includes("dXNlcjpwYXNz"));
  assert(!sanitized.includes("password=pass"));
  assert(sanitized.includes("https://example.test/x?token=[redacted]&ok=1"));
  assertEquals(
    displayWorkspaceUri("vscode-remote://user:pass@host/work?token=secret"),
    "vscode-remote://host/work?token=%5Bredacted%5D",
  );
  assertEquals(
    displayWorkspaceUri("custom://host/project#access_token=secret"),
    "custom://host/project",
  );
});

Deno.test("connection status reflects phases and keeps project failures visible while connected", () => {
  assertEquals(
    connectionStatusBar({ ...snapshot, phase: "disconnected" }).text,
    "$(plug) Maieutics: Disconnected",
  );
  assertEquals(
    connectionStatusBar({ ...snapshot, phase: "connecting" }).text,
    "$(sync~spin) Maieutics: Connecting",
  );
  assertEquals(connectionStatusBar(snapshot).text, "$(plug) Maieutics: Connected");

  const failed: ConnectionDiagnostics = {
    ...snapshot,
    folders: [{
      name: "project",
      uri: "file:///projects/project",
      scheme: "file",
      state: "failed",
      error: "Bearer secret rejected",
    }],
  };
  const status = connectionStatusBar(failed);
  assertEquals(status.text, "$(plug) Maieutics: Connected $(warning)");
  assert(status.tooltip.includes("1 editor folder failed to register."));

  const broken = connectionStatusBar({
    ...snapshot,
    phase: "failed",
    error: "token=secret unavailable",
  });
  assertEquals(broken.text, "$(warning) Maieutics: Connection failed");
  assert(!broken.tooltip.includes("secret"));
  assert(broken.tooltip.includes("token=[redacted]"));
});

Deno.test("connection picker exposes modes, folder outcomes, and all actions", () => {
  const items = connectionPickerItems({
    ...snapshot,
    folders: [
      snapshot.folders[0],
      snapshot.folders[1],
      {
        name: "pending",
        uri: "file:///projects/pending",
        scheme: "file",
        state: "pending",
      },
      {
        name: "broken",
        uri: "file:///projects/broken?token=secret",
        scheme: "file",
        state: "failed",
        error: "Bearer secret failed",
      },
    ],
  });
  assertEquals(items.find((item) => item.label === "Status")?.description, "Connected");
  assertEquals(
    items.find((item) => item.label === "Mode")?.description,
    "Attached external kernel",
  );
  assertEquals(
    ["project", "remote", "pending", "broken"].map((name) =>
      items.find((item) => item.label === name)?.description
    ),
    [
      "Registered",
      "Unsupported (not registered)",
      "Pending registration",
      "Registration failed",
    ],
  );
  const broken = items.find((item) => item.label === "broken");
  assert(broken?.detail && !broken.detail.includes("secret"));
  assertEquals(
    items.filter((item) => item.action).map(({ label, action }) => [label, action]),
    [
      ["Reconnect", "reconnect"],
      ["Show Output", "showOutput"],
      ["Open Settings", "openSettings"],
    ],
  );
});

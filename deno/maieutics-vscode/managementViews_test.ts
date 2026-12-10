/// <reference lib="deno.ns" />
import { assertEquals } from "@std/assert";
import {
  approvalSummary,
  permissionSummary,
  sandboxSummary,
  trustedPermissionUpdate,
  untrustedPermissionUpdate,
} from "./managementViews.ts";

Deno.test("an untrusted workspace pins Read-Only and clears the session override", () => {
  assertEquals(untrustedPermissionUpdate(), {
    preset: "read-only",
    session: { clear: true },
  });
  assertEquals(trustedPermissionUpdate(), { resetPreset: true });
});

Deno.test("permission summaries expose provenance and the active preset", () => {
  const summary = permissionSummary({
    sessionId: "s",
    preset: "workspace-write",
    configuredPreset: "read-only",
    presetOverridden: true,
    hasSessionOverride: true,
    rules: [{
      kind: "read",
      allowAll: false,
      denyAll: false,
      allow: [{ pattern: "/work", sources: ["preset", "session"] }],
      deny: [{ pattern: "/work/secret", sources: ["permissions.json"] }],
    }],
  });
  assertEquals(
    summary.includes("Preset workspace-write · configured read-only · process override"),
    true,
  );
  assertEquals(summary.includes("/work [preset,session]"), true);
  assertEquals(summary.includes("/work/secret [permissions.json]"), true);
});

Deno.test("approval and sandbox summaries report scopes and paths", () => {
  assertEquals(
    approvalSummary([{
      id: "a",
      tool: "terminal_run",
      classification: { readOnly: false, destructive: true },
      scope: { kind: "command", value: "/usr/bin/git status" },
    }]),
    "terminal_run · destructive · command: /usr/bin/git status",
  );
  assertEquals(approvalSummary([]), "No remembered approvals.");
  const sandbox = sandboxSummary({
    mode: "Prefer",
    launcherAvailable: false,
    detail: "No native launcher",
    readMode: "HostRead",
    writableRoots: ["/work"],
    protectedReadPaths: ["/secret"],
  });
  assertEquals(
    sandbox.includes("Process sandbox Prefer · read mode HostRead · launcher none"),
    true,
  );
  assertEquals(sandbox.includes("Writable roots: /work"), true);
  assertEquals(sandbox.includes("Protected read paths: /secret"), true);
});

Deno.test("the manifest declares limited untrusted-workspace support", async () => {
  const manifest = JSON.parse(
    await Deno.readTextFile(new URL("./package.json", import.meta.url)),
  ) as { capabilities?: { untrustedWorkspaces?: { supported?: string } } };
  assertEquals(manifest.capabilities?.untrustedWorkspaces?.supported, "limited");
});

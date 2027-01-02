/// <reference lib="deno.ns" />
import { assertEquals } from "@std/assert";
import {
  approvalSummary,
  managementSummary,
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

Deno.test("management summaries include prompt contributors and the latest composition", () => {
  const summary = managementSummary({
    configurationVersion: 1,
    reloadOutcome: "Applied",
    reloadAttempt: 1,
    profile: { overrideProfileId: null, effectiveProfileId: "profile" },
    workspaceRoot: "/workspace",
    projects: [],
    mcp: [],
    permissions: [],
    pluginHostState: "Ready",
    plugins: [],
    prompts: {
      contributors: [{
        id: "builtin:agents-md",
        source: "builtin:agents-md",
        sourceKind: "BuiltInPlugin",
        phase: "workspace",
        priority: 0,
        enabled: true,
      }],
      latestReport: {
        composedAt: "2026-01-01T00:00:00Z",
        runKind: "root",
        baseCharacters: 10,
        totalCharacters: 20,
        maxInstructionCharacters: 100,
        entries: [
          {
            id: "plugin",
            source: "builtin:agents-md",
            name: "workspace",
            sourceKind: "BuiltInPlugin",
            phase: "workspace",
            effectivePriority: 0,
            status: "Included",
            characters: 10,
            truncated: false,
          },
          {
            id: "plugin",
            source: "builtin:output-target",
            name: "output-target",
            sourceKind: "BuiltInPlugin",
            phase: "capabilities",
            effectivePriority: 0,
            status: "Filtered",
            reason: "not applicable to this run",
            characters: 0,
            truncated: false,
          },
        ],
      },
    },
    subagentProfiles: [{
      name: "researcher",
      source: "builtin:subagent-profiles",
      isBuiltIn: true,
      enabled: true,
    }],
  });
  assertEquals(summary.includes("Prompts 1/1 contributors enabled"), true);
  assertEquals(
    summary.includes("Prompt composition 20/100 chars · 2 entries · 1 skipped · 0 truncated"),
    true,
  );
  assertEquals(
    summary.includes("Subagent profiles researcher (builtin:subagent-profiles)"),
    true,
  );
});

Deno.test("permission summaries expose provenance and the active preset", () => {
  const summary = permissionSummary({
    sessionId: "s",
    preset: "workspace-write",
    configuredPreset: "read-only",
    presetOverridden: true,
    hasSessionOverride: true,
    rules: [{
      scope: "process",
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
  assertEquals(summary.includes("process · read"), true);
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

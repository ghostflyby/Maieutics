import type {
  ApprovalEntry,
  ManagementSnapshot,
  PermissionReport,
  PermissionUpdate,
  PluginDeclaration,
  SandboxStatus,
} from "../maieutics-frontend/frontendManagement.ts";

export function managementSummary(state: ManagementSnapshot): string {
  return [
    `Configuration revision ${state.configurationVersion} · reload ${state.reloadOutcome} (attempt ${state.reloadAttempt})`,
    `Next model ${state.profile.effectiveProfileId ?? "Unavailable"} · Override ${
      state.profile.overrideProfileId ?? "Default"
    }`,
    `Workspace ${state.workspaceRoot}`,
    ...state.projects.map((project) =>
      `Project ${project.name} · ${project.state} · ${project.path}`
    ),
    ...state.mcp.map((server) =>
      `MCP ${server.id} · ${server.transport} · ${server.state} · ${server.availableTools}/${server.totalTools} tools`
    ),
    ...state.permissions.map((permission) =>
      `Workspace tool permission ${permission.kind} · ${
        permission.allowAll ? "all" : permission.allows
      } allowed · ${permission.denyAll ? "all" : permission.denies} denied`
    ),
    `Plugin host ${state.pluginHostState}`,
    ...state.plugins.map((plugin) =>
      `Plugin ${plugin.name} · ${plugin.state} · ${plugin.workers} workers`
    ),
    ...(state.pluginRecommendations ?? []).map((recommendation) =>
      `Recommended plugin ${recommendation.name} · ${recommendation.source}${
        recommendation.ref ? ` @ ${recommendation.ref}` : ""
      } · ${
        recommendation.installed
          ? recommendation.approved ? "installed and approved" : "installed, pending approval"
          : "not installed"
      }${recommendation.rationale ? ` · ${recommendation.rationale}` : ""}`
    ),
    ...(state.prompts ? promptSummary(state.prompts) : []),
    ...(state.subagentProfiles?.length
      ? [
        `Subagent profiles ${
          state.subagentProfiles.map((profile) =>
            `${profile.name} (${profile.source}${profile.enabled ? "" : ", disabled"})`
          ).join(", ")
        }`,
      ]
      : []),
    ...(state.sandbox ? [sandboxSummary(state.sandbox)] : []),
  ].join("\n");
}

function promptSummary(prompts: ManagementSnapshot["prompts"]): string[] {
  if (!prompts) return [];
  const enabled = prompts.contributors.filter((contributor) => contributor.enabled).length;
  const report = prompts.latestReport;
  if (!report) {
    return [
      `Prompts ${enabled}/${prompts.contributors.length} contributors enabled · no composition yet`,
    ];
  }
  const skipped = report.entries.filter((entry) => entry.status !== "Included").length;
  const truncated = report.entries.filter((entry) => entry.truncated).length;
  return [
    `Prompts ${enabled}/${prompts.contributors.length} contributors enabled`,
    `Prompt composition ${report.totalCharacters}/${report.maxInstructionCharacters} chars · ` +
    `${report.entries.length} entries · ${skipped} skipped · ${truncated} truncated`,
  ];
}

export function permissionSummary(report: PermissionReport): string {
  return [
    `Preset ${report.preset} · configured ${report.configuredPreset}${
      report.presetOverridden ? " · process override" : ""
    }`,
    report.hasSessionOverride ? "Session override active" : "No session override",
    ...report.rules.map((rule) => {
      const allows = rule.allow.map((item) => `${item.pattern} [${item.sources.join(",")}]`);
      const denies = rule.deny.map((item) => `${item.pattern} [${item.sources.join(",")}]`);
      return `${rule.scope} · ${rule.kind} · allow ${
        rule.allowAll ? "all" : allows.join(", ") || "0"
      } · deny ${rule.denyAll ? "all" : denies.join(", ") || "0"}`;
    }),
  ].join("\n");
}

export function approvalSummary(entries: readonly ApprovalEntry[]): string {
  return entries.length === 0
    ? "No remembered approvals."
    : entries.map((entry) =>
      `${entry.tool}${entry.classification?.destructive ? " · destructive" : ""}${
        entry.scope ? ` · ${entry.scope.kind}: ${entry.scope.value}` : ""
      }`
    ).join("\n");
}

export function sandboxSummary(status: SandboxStatus): string {
  return [
    `Process sandbox ${status.mode} · read mode ${status.readMode ?? "unknown"} · launcher ${
      status.launcher ?? "none"
    }`,
    status.detail,
    `Writable roots: ${status.writableRoots.join(", ") || "none"}`,
    `Protected read paths: ${status.protectedReadPaths.join(", ") || "none"}`,
  ].join("\n");
}

/** The policy an untrusted workspace applies on connection: Read-Only with no session
 * override, so a workspace the user has not trusted cannot widen access. */
export function untrustedPermissionUpdate(): PermissionUpdate {
  return { preset: "read-only", session: { clear: true } };
}

/** Restores the configured preset once the user trusts the workspace. */
export function trustedPermissionUpdate(): PermissionUpdate {
  return { resetPreset: true };
}

export function declarationSummary(review: PluginDeclaration): string {
  return [
    `${review.name} · ${review.state}`,
    `Proposed fingerprint ${review.fingerprint}`,
    ...review.proposed.map((item) =>
      [item.kind, item.name, item.value].filter(Boolean).join(" · ")
    ),
    `Approved fingerprint ${review.approvedFingerprint ?? "None"}`,
    ...review.approved?.map((item) =>
      [item.kind, item.name, item.value].filter(Boolean).join(" · ")
    ) ?? [],
  ].join("\n");
}

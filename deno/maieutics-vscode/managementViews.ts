import * as vscode from "vscode";
import { randomUUID } from "node:crypto";
import type {
  FileReview,
  ManagementSnapshot,
  PluginDeclaration,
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
  ].join("\n");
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

export class FileReviewDocuments implements vscode.Disposable {
  private readonly previews = new Map<string, string>();
  private readonly registration = vscode.workspace.registerTextDocumentContentProvider(
    "maieutics-review",
    {
      provideTextDocumentContent: (uri) => this.previews.get(uri.toString()) ?? "Preview expired.",
    },
  );

  async show(review: FileReview): Promise<void> {
    const id = randomUUID();
    const before = vscode.Uri.from({
      scheme: "maieutics-review",
      authority: id,
      path: `/${review.file.path}`,
      query: "before",
    });
    const after = before.with({ query: "after" });
    this.previews.set(before.toString(), review.beforePreview);
    this.previews.set(after.toString(), review.afterPreview);
    while (this.previews.size > 32) {
      const first = this.previews.keys().next();
      if (first.done) break;
      this.previews.delete(first.value);
    }
    const label = review.previewTruncated ? "truncated preview" : "tracked change";
    await vscode.commands.executeCommand(
      "vscode.diff",
      before,
      after,
      `${review.file.path} (${label})`,
      { preview: true },
    );
  }

  dispose() {
    this.registration.dispose();
    this.previews.clear();
  }
}

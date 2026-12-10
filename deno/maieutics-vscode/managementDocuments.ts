import * as vscode from "vscode";
import { randomUUID } from "node:crypto";
import type { FileReview } from "../maieutics-frontend/frontendManagement.ts";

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

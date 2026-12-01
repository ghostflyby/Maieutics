import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
export interface ComposerActionsModel {
  uploading: boolean;
  uploadDisabled: boolean;
  queueCount: number;
  onUpload(): void;
  onQueue(): void;
}
/** Optional composer-adjacent actions, independently usable without the editor itself. */
export const ComposerActions = boundComponent<ComposerActionsModel>(
  "ComposerActions",
  (m) =>
    h("footer", { class: "mweb-composer-actions" }, [
      action(m.uploading ? "附件上传中…" : "上传附件", m.onUpload, m.uploadDisabled || m.uploading),
      action(`队列 ${m.queueCount}`, m.onQueue),
    ]),
);

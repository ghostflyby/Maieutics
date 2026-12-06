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
  (m, t) =>
    h("footer", { class: "mweb-composer-actions" }, [
      action(
        m.uploading ? t("uploadingAttachment") : t("uploadAttachment"),
        m.onUpload,
        m.uploadDisabled || m.uploading,
      ),
      action(t("queueCount", m.queueCount), m.onQueue),
    ]),
);

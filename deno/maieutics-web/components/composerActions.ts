import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
export interface ComposerActionsModel {
  queueCount: number;
  onQueue(): void;
}
/** Optional composer-adjacent actions, independently usable without the editor itself. */
export const ComposerActions = boundComponent<ComposerActionsModel>(
  "ComposerActions",
  (m, t) =>
    h("footer", { class: "mweb-composer-actions" }, [
      action(t("queueCount", m.queueCount), m.onQueue),
    ]),
);

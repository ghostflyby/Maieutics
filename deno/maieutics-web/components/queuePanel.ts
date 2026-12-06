import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import type { QueueModel } from "../contracts.ts";
export const QueuePanel = boundComponent<QueueModel>(
  "QueuePanel",
  (m, t) =>
    h("section", { class: "mweb-queue", "aria-label": t("sessionQueue") }, [
      h("h2", t("queuedTurns")),
      !m.queue?.items.length ? h("p", t("queueEmpty")) : null,
      h(
        "ol",
        (m.queue?.items ?? []).map((item) =>
          h("li", { key: item.id }, [
            h("p", item.text ?? item.id),
            action(t("removeQueuedItem"), () => m.onRemove(item.id), m.disabled),
          ])
        ),
      ),
      m.queue?.items.length ? action(t("clearQueue"), m.onClear, m.disabled) : null,
    ]),
);

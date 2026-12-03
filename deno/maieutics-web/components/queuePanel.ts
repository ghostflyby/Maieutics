import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import type { QueueModel } from "../contracts.ts";
export const QueuePanel = boundComponent<QueueModel>(
  "QueuePanel",
  (m, t) =>
    h("section", { class: "mweb-queue", "aria-label": t("会话队列") }, [
      h("h2", t("等待队列")),
      !m.queue?.items.length ? h("p", t("暂无等待项。")) : null,
      h(
        "ol",
        (m.queue?.items ?? []).map((item) =>
          h("li", { key: item.id }, [
            h("p", item.text ?? item.id),
            action(t("移除等待项"), () => m.onRemove(item.id), m.disabled),
          ])
        ),
      ),
      m.queue?.items.length ? action(t("清空等待项"), m.onClear, m.disabled) : null,
    ]),
);

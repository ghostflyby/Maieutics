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
            h(
              "p",
              item.input?.text || item.input?.context?.map((selection) =>
                selection.name
              ).join(", ") || item.text || item.id,
            ),
            action(t("移除等待项"), () => m.onRemove(item.id), m.disabled),
          ])
        ),
      ),
      m.queue?.items.length ? action(t("清空等待项"), m.onClear, m.disabled) : null,
      h(
        "ul",
        (m.queue?.outcomes ?? []).filter((outcome) => outcome.state === "failed" && !outcome.runId)
          .map((outcome) =>
            h("li", { key: outcome.itemId }, [
              h(
                "p",
                { role: "status" },
                `${outcome.error?.code ?? "admission_failed"}: ${
                  outcome.error?.message ?? outcome.itemId
                }`,
              ),
              m.recoveries?.some((item) => item.itemId === outcome.itemId)
                ? [
                  action(t("恢复草稿"), () => m.onRestore?.(outcome.itemId), m.disabled),
                  action(t("忽略恢复"), () => m.onDismiss?.(outcome.itemId), m.disabled),
                ]
                : h("p", t("原草稿属于其他主机或已过期。")),
            ])
          ),
      ),
      m.recoveries?.length && m.queue?.outcomes === undefined
        ? h(
          "p",
          { role: "status" },
          t("queue_recovery_unavailable：当前内核不提供队列结果关联，请升级后核对历史。"),
        )
        : m.recoveries?.some((item) =>
            !m.queue?.outcomes?.some((outcome) => outcome.itemId === item.itemId)
          )
        ? h(
          "p",
          { role: "status" },
          t("queue_item_expired：队列关联已过期，请核对历史后再决定是否重新发送。"),
        )
        : null,
    ]),
);

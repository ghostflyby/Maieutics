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
            h(
              "p",
              item.input?.text || item.input?.context?.map((selection) =>
                selection.name
              ).join(", ") || item.text || item.id,
            ),
            action(t("removeQueuedItem"), () => m.onRemove(item.id), m.disabled),
          ])
        ),
      ),
      m.queue?.items.length ? action(t("clearQueue"), m.onClear, m.disabled) : null,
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
                  action(t("restoreDraft"), () => m.onRestore?.(outcome.itemId), m.disabled),
                  action(t("dismissRecovery"), () => m.onDismiss?.(outcome.itemId), m.disabled),
                ]
                : h("p", t("draftRecoveryUnavailable")),
            ])
          ),
      ),
      m.recoveries?.length && m.queue?.outcomes === undefined
        ? h(
          "p",
          { role: "status" },
          t("queueRecoveryUnavailable"),
        )
        : m.recoveries?.some((item) =>
            !m.queue?.outcomes?.some((outcome) => outcome.itemId === item.itemId)
          )
        ? h(
          "p",
          { role: "status" },
          t("queueRecoveryExpired"),
        )
        : null,
    ]),
);

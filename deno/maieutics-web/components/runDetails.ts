import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import { type RunDetailsModel, runLabels } from "../contracts.ts";
export const RunDetails = boundComponent<RunDetailsModel>(
  "RunDetails",
  (m, t) =>
    h("section", { class: "mweb-run-details", "aria-label": t("runDetails") }, [
      h("h2", t("runDetails")),
      h("p", t(runLabels[m.state])),
      m.message ? h("p", m.message) : null,
      m.model ? h("p", `${m.model.provider} · ${m.model.model}`) : null,
      m.usage ? h("pre", JSON.stringify(m.usage, null, 2)) : null,
      ...m.tools.map((tool) =>
        h("details", { key: tool.id }, [
          h("summary", `${tool.name} · ${tool.status}`),
          h("pre", tool.detail + (tool.detailTruncated ? `\n[${t("toolDetailTruncated")}]` : "")),
        ])
      ),
      ...(m.children ?? []).map((child) =>
        h("details", { key: child.runId }, [
          h("summary", t("subagentStatus", child.status)),
          h("pre", child.text),
          child.status === "running" && m.onCancelChild
            ? action(t("stopSubagent"), () => m.onCancelChild?.(child.runId), m.disabled)
            : null,
        ])
      ),
    ]),
);

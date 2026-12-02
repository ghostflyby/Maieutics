import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import { type RunDetailsModel, runLabels } from "../contracts.ts";
export const RunDetails = boundComponent<RunDetailsModel>(
  "RunDetails",
  (m) =>
    h("section", { class: "mweb-run-details", "aria-label": "运行详情" }, [
      h("h2", "运行详情"),
      h("p", runLabels[m.state]),
      m.message ? h("p", m.message) : null,
      m.model ? h("p", `${m.model.provider} · ${m.model.model}`) : null,
      m.usage ? h("pre", JSON.stringify(m.usage, null, 2)) : null,
      ...m.tools.map((tool) =>
        h("details", { key: tool.id }, [
          h("summary", `${tool.name} · ${tool.status}`),
          h("pre", tool.detail),
        ])
      ),
      ...(m.children ?? []).map((child) =>
        h("details", { key: child.runId }, [
          h("summary", `子代理 · ${child.status}`),
          h("pre", child.text),
          child.status === "running" && m.onCancelChild
            ? action("停止此子代理", () => m.onCancelChild?.(child.runId), m.disabled)
            : null,
        ])
      ),
    ]),
);

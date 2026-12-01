import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import { type RunControlsModel, runLabels } from "../contracts.ts";
/** Addressed run controls have no dependency on history or a header. */
export const RunControls = boundComponent<RunControlsModel>(
  "RunControls",
  (m) =>
    h("section", { class: "mweb-run-controls", "aria-label": "运行控制" }, [
      h("span", { role: "status" }, runLabels[m.run.state]),
      ...(m.run.runId && ["running", "waiting", "stopping"].includes(m.run.state)
        ? [action("停止", m.onStop, m.disabled || m.run.state === "stopping", "mweb-stop")]
        : []),
    ]),
);

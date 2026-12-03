import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import { type RunControlsModel, runLabels } from "../contracts.ts";
/** Addressed run controls have no dependency on history or a header. */
export const RunControls = boundComponent<RunControlsModel>(
  "RunControls",
  (m, t) =>
    h("section", { class: "mweb-run-controls", "aria-label": t("运行控制") }, [
      h("span", { role: "status" }, t(runLabels[m.run.state])),
      ...(m.run.runId && ["running", "waiting", "stopping"].includes(m.run.state)
        ? [action(t("停止"), m.onStop, m.disabled || m.run.state === "stopping", "mweb-stop")]
        : []),
    ]),
);

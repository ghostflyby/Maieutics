import { h } from "vue";
import { formatMessage } from "../localize.ts";
import { action, boundComponent } from "./binding.ts";
import type { ConnectionModel } from "../contracts.ts";
export const ConnectionNotice = boundComponent<ConnectionModel>(
  "ConnectionNotice",
  (m, t) =>
    h(
      "section",
      { class: "mweb-connection", "aria-label": t("connectionStatus"), role: "status" },
      [
        h(
          "span",
          m.state === "connected"
            ? t("connectedToKernel")
            : m.state === "connecting"
            ? t("connecting")
            : t("disconnectedRunUnknown"),
        ),
        m.error ? h("p", { class: "mweb-error" }, formatMessage(t, m.error)) : null,
        m.state === "offline" ? action(t("reconnect"), m.onReconnect) : null,
      ],
    ),
);

import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import type { ConnectionModel } from "../contracts.ts";
export const ConnectionNotice = boundComponent<ConnectionModel>(
  "ConnectionNotice",
  (m, t) =>
    h("section", { class: "mweb-connection", "aria-label": t("连接状态"), role: "status" }, [
      h(
        "span",
        m.state === "connected"
          ? t("已连接本机内核")
          : m.state === "connecting"
          ? t("正在连接…")
          : t("连接中断，运行状态待确认"),
      ),
      m.error ? h("p", { class: "mweb-error" }, t(m.error)) : null,
      m.state === "offline" ? action(t("重新连接"), m.onReconnect) : null,
    ]),
);

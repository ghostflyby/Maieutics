import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import type { SessionListModel } from "../contracts.ts";
import { runLabels } from "../contracts.ts";

/** A session navigator usable without the application shell or a router. */
export const SessionList = boundComponent<SessionListModel>(
  "SessionList",
  (m) =>
    h("nav", { class: "mweb-sessions", "aria-label": "会话列表" }, [
      action("＋ 新建对话", m.onCreate, m.busy, "mweb-primary"),
      ...m.sessions.map((session) =>
        h("button", {
          key: session.id,
          type: "button",
          "aria-current": m.selected === session.id ? "page" : undefined,
          onClick: () => m.onSelect(session.id),
        }, [
          h("strong", session.title || `会话 ${session.id.slice(0, 8)}`),
          h("small", session.state ? runLabels[session.state] : `${session.turns} 轮对话`),
        ])
      ),
      action("打开本地快照", m.onSnapshot),
      action("设置", m.onSettings),
    ]),
);

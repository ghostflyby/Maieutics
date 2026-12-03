import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import type { SessionListModel } from "../contracts.ts";
import { runLabels } from "../contracts.ts";

/** A session navigator usable without the application shell or a router. */
export const SessionList = boundComponent<SessionListModel>(
  "SessionList",
  (m, t) =>
    h("nav", { class: "mweb-sessions", "aria-label": t("会话列表") }, [
      action(t("＋ 新建对话"), m.onCreate, m.busy, "mweb-primary"),
      ...((m.openSessionIds ? [true, false] : [undefined]).flatMap((open) => [
        ...(open === undefined ? [] : [h("h2", t(open ? "本标签页已打开" : "最近会话"))]),
        ...m.sessions.filter((session) =>
          open === undefined || m.openSessionIds?.includes(session.id) === open
        ).map((session) =>
          h("button", {
            key: session.id,
            type: "button",
            "aria-current": m.selected === session.id ? "page" : undefined,
            onClick: () => m.onSelect(session.id),
          }, [
            h("strong", session.title || t("会话 {0}", session.id.slice(0, 8))),
            h(
              "small",
              session.state ? t(runLabels[session.state]) : t("{0} 轮对话", session.turns),
            ),
          ])
        ),
      ])),
      action(t("打开本地快照"), m.onSnapshot),
      action(t("设置"), m.onSettings),
    ]),
);

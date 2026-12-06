import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import type { SessionListModel } from "../contracts.ts";
import { runLabels } from "../contracts.ts";

/** A session navigator usable without the application shell or a router. */
export const SessionList = boundComponent<SessionListModel>(
  "SessionList",
  (m, t) =>
    h("nav", { class: "mweb-sessions", "aria-label": t("sessionList") }, [
      action(t("createConversation"), m.onCreate, m.busy, "mweb-primary"),
      ...((m.openSessionIds ? [true, false] : [undefined]).flatMap((open) => [
        ...(open === undefined ? [] : [h("h2", t(open ? "openInThisTab" : "recentSessions"))]),
        ...m.sessions.filter((session) =>
          open === undefined || m.openSessionIds?.includes(session.id) === open
        ).map((session) =>
          h("button", {
            key: session.id,
            type: "button",
            "aria-current": m.selected === session.id ? "page" : undefined,
            onClick: () => m.onSelect(session.id),
          }, [
            h("strong", session.title || t("untitledSession", session.id.slice(0, 8))),
            h(
              "small",
              session.state ? t(runLabels[session.state]) : t("turnCount", session.turns),
            ),
          ])
        ),
      ])),
      action(t("openLocalSnapshot"), m.onSnapshot),
      action(t("settings"), m.onSettings),
    ]),
);

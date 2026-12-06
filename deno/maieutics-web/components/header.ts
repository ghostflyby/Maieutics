import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import { RunControls } from "./runControls.ts";
import type { HeaderModel } from "../contracts.ts";
/** Useful semantic root; composing controls adds no decorative card/frame hierarchy. */
export const ConversationHeader = boundComponent<HeaderModel>(
  "ConversationHeader",
  (m, t) =>
    h("header", { class: "mweb-header" }, [
      h("h1", m.title),
      m.readonly ? null : action(t("renameSession"), m.onRename),
      m.readonly ? null : h(RunControls, { model: m, localize: t }),
      m.readonly ? null : action(t("details"), m.onDetails),
    ]),
);

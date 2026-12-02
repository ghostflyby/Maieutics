import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
import { RunControls } from "./runControls.ts";
import type { HeaderModel } from "../contracts.ts";
/** Useful semantic root; composing controls adds no decorative card/frame hierarchy. */
export const ConversationHeader = boundComponent<HeaderModel>(
  "ConversationHeader",
  (m) =>
    h("header", { class: "mweb-header" }, [
      h("h1", m.title),
      m.readonly ? null : action("重命名", m.onRename),
      m.readonly ? null : h(RunControls, { model: m }),
      m.readonly ? null : action("详情", m.onDetails),
    ]),
);

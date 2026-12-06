import { defineComponent, h, type PropType } from "vue";
import {
  ConversationHistory,
  type ConversationHost,
  type ConversationLocalizer,
  type ConversationViewState,
} from "../../maieutics-ui/mod.ts";
import { defaultLocalizer } from "../localize.ts";
/** Read-only history composition has no live transport or hidden composer. */
export const SnapshotReader = defineComponent({
  name: "SnapshotReader",
  props: {
    view: { type: Object as PropType<ConversationViewState>, required: true },
    host: { type: Object as PropType<ConversationHost>, required: true },
    localize: { type: Function as PropType<ConversationLocalizer>, required: true },
    title: { type: String, default: () => defaultLocalizer("readOnlySnapshot") },
  },
  setup: (props) => () =>
    h(ConversationHistory, {
      view: props.view,
      host: props.host,
      localize: props.localize,
      title: props.title,
    }),
});

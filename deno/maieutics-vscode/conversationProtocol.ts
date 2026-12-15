export type {
  ViewChange,
  ViewContent,
  ViewEntry,
  ViewFrame,
  ViewPage,
} from "../maieutics-frontend/frontendConversation.ts";

/** Embedded document address; the generation scopes both the HTML and its Actor connection. */
export interface ViewAddress {
  version: 1;
  sessionId: string;
  viewId: string;
  generation: string;
}

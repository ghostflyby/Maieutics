import type { FetchDiagnostics } from "../../maieutics-frontend/frontendConversation.ts";
import type { ConversationLocalizer } from "../localization.ts";
import messages from "../locales/en.json" with { type: "json" };

export function fetchDiagnosticText(
  fetch: FetchDiagnostics | undefined,
  localize: ConversationLocalizer,
): string | undefined {
  if (!fetch) return;
  const details = [fetch.contentType];
  if (fetch.bodyTruncated) details.push(localize(messages.fetchBodyLimit));
  if (fetch.contentTruncated) details.push(localize(messages.fetchCharacterLimit));
  if (fetch.truncated && !fetch.bodyTruncated && !fetch.contentTruncated) {
    details.push(localize(messages.fetchTruncated));
  }
  return details.join(" · ");
}

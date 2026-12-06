import { h } from "vue";
import { boundComponent } from "./binding.ts";
import { RequestForm } from "./requestForm.ts";
import type { RequestListModel } from "../contracts.ts";
export const PendingRequestList = boundComponent<RequestListModel>(
  "PendingRequestList",
  (m, t) =>
    h(
      "section",
      { class: "mweb-requests", "aria-label": t("pendingRequests") },
      m.requests.map((request) =>
        h(RequestForm, {
          key: request.requestId,
          localize: t,
          model: {
            request,
            busy: m.busy.has(request.requestId),
            error: m.errors.get(request.requestId),
            onAnswer: (action: string, value: string) => m.onAnswer(request, action, value),
          },
        })
      ),
    ),
);

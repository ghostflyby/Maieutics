import { h } from "vue";
import { type BrowserMessage, formatMessage } from "../localize.ts";
import { action, boundComponent } from "./binding.ts";
export interface AuthorizationModel {
  busy: boolean;
  error?: BrowserMessage;
  onDiscovery(): void;
  onSnapshot(): void;
}
/** Credential-free page binding: only the host performs authorization or reads selected files. */
export const AuthorizationView = boundComponent<AuthorizationModel>(
  "AuthorizationView",
  (m, t) =>
    h("section", { class: "mweb-authorize" }, [
      h("h1", "Maieutics"),
      h("p", m.busy ? t("authorizing") : t("authorizeTab")),
      h(
        "p",
        t("authorizationInstructions"),
      ),
      action(t("selectDiscoveryFile"), m.onDiscovery, m.busy),
      action(t("openReadOnlySnapshot"), m.onSnapshot),
      m.error ? h("p", { role: "alert" }, formatMessage(t, m.error)) : null,
    ]),
);

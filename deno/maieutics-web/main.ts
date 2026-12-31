import { BrowserApplication, preferredLocale } from "./application.ts";
import { loadLocale } from "./localize.ts";
const root = document.getElementById("application");
if (!root) throw new Error("Missing application root");
const fragment = new URLSearchParams(location.hash.slice(1));
const grant = fragment.get("grant");
if (location.hash) history.replaceState(null, "", location.pathname + location.search);
const application = new BrowserApplication(root);
const locale = preferredLocale();
await loadLocale(locale);
application.mount(locale);
if (grant) application.act(() => application.authorize(grant));
addEventListener("beforeunload", (event) => {
  if (application.hasDrafts) event.preventDefault();
});
addEventListener("pagehide", (event) => {
  if (!event.persisted) {
    void application.dispose().catch(() => console.error("Browser attachment cleanup failed."));
  }
});

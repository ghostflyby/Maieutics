import { BrowserApplication } from "./application.ts";
const root = document.getElementById("application");
if (!root) throw new Error("Missing application root");
const fragment = new URLSearchParams(location.hash.slice(1));
const grant = fragment.get("grant");
if (location.hash) history.replaceState(null, "", location.pathname + location.search);
const application = new BrowserApplication(root);
application.mount();
if (grant) application.act(() => application.authorize(grant));
addEventListener("beforeunload", (event) => {
  if (application.hasDrafts) event.preventDefault();
});
addEventListener("pagehide", (event) => {
  if (!event.persisted) {
    void application.dispose().catch(() => console.error("Browser attachment cleanup failed."));
  }
});

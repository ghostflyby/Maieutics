import { ConversationRuntime, mountConversationComposer } from "../mod.ts";
import { FixtureConversation } from "../fixtures/conversation.ts";
import type { PluginViewRequest, PluginViews } from "../../maieutics-frontend/frontendProtocol.ts";

function find(selector: string): Promise<HTMLElement> {
  return new Promise((resolve) => {
    const check = () => {
      const element = document.querySelector<HTMLElement>(selector);
      if (element) {
        observer.disconnect();
        resolve(element);
      }
    };
    const observer = new MutationObserver(check);
    observer.observe(document.body, { subtree: true, childList: true, attributes: true });
    check();
  });
}

export async function runBrowserConformance() {
  const runtime = new ConversationRuntime("views", new FixtureConversation("views", 1));
  const view = runtime.attachView("views");
  const root = document.createElement("div");
  const toolbar = document.createElement("div");
  toolbar.id = "plugin-toolbar";
  const navigation = document.createElement("aside");
  navigation.id = "plugin-sidebar";
  const inspector = document.createElement("aside");
  inspector.id = "plugin-inspector";
  document.body.append(toolbar, navigation, inspector, root);
  const calls: PluginViewRequest[] = [];
  const closed = Promise.withResolvers<void>();
  const service: PluginViews = {
    list: () =>
      Promise.resolve({
        plugins: [
          {
            id: "probe",
            name: "Probe",
            approvalState: "Approved",
            hasSubmitTool: true,
            slots: ["sidebarView", "inspectorTab", "composerAction", "toolbarAction"],
            form: { fields: [{ name: "term", type: "text", required: true }] },
          },
          {
            id: "blocked",
            name: "Blocked",
            approvalState: "PendingApproval",
            slots: ["toolbarAction"],
            pageUrl: "invalid",
          },
        ],
      }),
    change(plugin, body) {
      if (plugin !== "probe") throw new Error("wrong plugin");
      calls.push(body);
      if (body.action === "cancel") closed.resolve();
      return Promise.resolve({
        viewId: body.viewId ?? String(calls.length),
        state: body.action === "mount"
          ? "mounted"
          : body.action === "submit"
          ? "submitted"
          : "updated",
        result: { status: "ok" },
      });
    },
    open: () => Promise.reject(new Error("unauthorized page")),
  };
  const mounted = mountConversationComposer(root, {
    view,
    actions: { pluginViews: service },
    onSubmit: () => {},
  });
  try {
    const sidebar = await find('[data-plugin-slot="sidebarView"]');
    if (
      !navigation.contains(sidebar) || toolbar.textContent?.includes("Blocked") ||
      !inspector.contains(await find('[data-plugin-slot="inspectorTab"]')) ||
      !toolbar.contains(await find('[data-plugin-slot="toolbarAction"]')) ||
      !root.contains(await find('[data-plugin-slot="composerAction"]'))
    ) {
      throw new Error("invalid toolbar");
    }
    sidebar.click();
    await find('.mui-plugin-view[data-slot="sidebarView"] input');
    (await find('[data-plugin-slot="inspectorTab"]')).click();
    await find('.mui-plugin-view[data-slot="inspectorTab"] input');
    if (calls[1]?.action !== "unmount") throw new Error("stale view");
    (await find(".mui-plugin-view header button")).click();
    await closed.promise;
    (await find('[data-plugin-slot="composerAction"]')).click();
    const input = await find(".mui-plugin-view input") as HTMLInputElement;
    input.value = "query";
    input.dispatchEvent(new Event("input", { bubbles: true }));
    const button = await find('.mui-plugin-view button[type="submit"]');
    button.click();
    button.click();
    await find('.mui-plugin-view [role="status"]');
    if (
      calls.filter((item) => item.action === "submit").length !== 1 ||
      calls.find((item) => item.action === "update")?.values?.term !== "query"
    ) throw new Error("invalid submission");
    (await find('[data-plugin-slot="toolbarAction"]')).click();
    await find('.mui-plugin-view[data-slot="toolbarAction"] input');
  } finally {
    mounted.unmount();
    view.dispose();
    await runtime.dispose();
    toolbar.remove();
    navigation.remove();
    inspector.remove();
    root.remove();
  }
  if (calls.at(-1)?.action !== "unmount" || document.querySelector(".mui-plugin-view")) {
    throw new Error("view leak");
  }
  return ["approved plugin slots and independent form lifecycle"];
}

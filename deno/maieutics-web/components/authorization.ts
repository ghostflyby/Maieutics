import { h } from "vue";
import { action, boundComponent } from "./binding.ts";
export interface AuthorizationModel {
  busy: boolean;
  error?: string;
  onDiscovery(): void;
  onSnapshot(): void;
}
/** Credential-free page binding: only the host performs authorization or reads selected files. */
export const AuthorizationView = boundComponent<AuthorizationModel>(
  "AuthorizationView",
  (m, t) =>
    h("section", { class: "mweb-authorize" }, [
      h("h1", "Maieutics"),
      h("p", m.busy ? t("正在授权本机连接…") : t("需要授权此浏览器标签页")),
      h(
        "p",
        t("使用启动终端中的一次性链接。链接过期或刷新后，也可以选择属于当前内核的本机发现文件。"),
      ),
      action(t("选择本机发现文件"), m.onDiscovery, m.busy),
      action(t("只读打开交互快照"), m.onSnapshot),
      m.error ? h("p", { role: "alert" }, t(m.error)) : null,
    ]),
);

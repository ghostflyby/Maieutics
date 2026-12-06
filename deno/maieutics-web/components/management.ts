import { defineComponent, h, onScopeDispose, type PropType, ref, shallowRef } from "vue";
import {
  type DeclarationItem,
  type FileChange,
  type FileReview,
  managementClient,
  type ManagementRequest,
  type ManagementSnapshot,
  type PluginDeclaration,
} from "../../maieutics-frontend/frontendManagement.ts";

export const ManagementPanel = defineComponent({
  props: {
    sessionId: { type: String, required: true },
    request: { type: Function as PropType<ManagementRequest>, required: true },
    mode: { type: String as PropType<"status" | "changes">, required: true },
    runId: String,
  },
  setup(props) {
    const owner = new AbortController();
    onScopeDispose(() => owner.abort());
    const client = managementClient(props.request, props.sessionId, owner.signal);
    const snapshot = shallowRef<ManagementSnapshot>();
    const plugin = shallowRef<PluginDeclaration>();
    const files = shallowRef<FileChange[]>();
    const file = shallowRef<FileReview>();
    const notice = ref("");
    const busy = ref(false);
    const run = async (work: () => Promise<void>) => {
      if (busy.value) return;
      busy.value = true;
      notice.value = "";
      try {
        await work();
      } catch (error) {
        if (!owner.signal.aborted) {
          notice.value = error instanceof Error ? error.message : String(error);
        }
      } finally {
        busy.value = false;
      }
    };
    const reload = () =>
      run(async () => {
        if (props.mode === "status") {
          snapshot.value = await client.status();
          plugin.value = undefined;
        } else {
          files.value = await client.changes(props.runId);
          file.value = undefined;
        }
      });
    void reload();
    const button = (label: string, onClick: () => void) =>
      h("button", { type: "button", disabled: busy.value, onClick }, label);
    const list = (title: string, entries: string[]) =>
      h("section", [
        h("h3", title),
        entries.length ? h("ul", entries.map((entry) => h("li", entry))) : h("p", "None"),
      ]);
    const declaration = (title: string, entries: DeclarationItem[]) =>
      list(
        title,
        entries.map((entry) => [entry.kind, entry.name, entry.value].filter(Boolean).join(" · ")),
      );
    return () =>
      h("section", {
        class: "mweb-management",
        "aria-label": props.mode === "status" ? "Kernel status" : "File changes",
      }, [
        h("h2", props.mode === "status" ? "Kernel status" : "File changes"),
        button("Refresh", reload),
        busy.value ? h("p", { role: "status" }, "Loading…") : null,
        notice.value ? h("p", { role: "alert" }, notice.value) : null,
        snapshot.value
          ? [
            h(
              "p",
              `Configuration revision ${snapshot.value.configurationVersion} · reload ${snapshot.value.reloadOutcome} (attempt ${snapshot.value.reloadAttempt})`,
            ),
            h(
              "p",
              `Next model ${
                snapshot.value.profile.effectiveProfileId ?? "Unavailable"
              } · Override ${snapshot.value.profile.overrideProfileId ?? "Default"}`,
            ),
            h("p", snapshot.value.workspaceRoot),
            list(
              "Projects",
              snapshot.value.projects.map((project) =>
                `${project.name} · ${project.state} · ${project.path}`
              ),
            ),
            list(
              "MCP servers",
              snapshot.value.mcp.map((server) =>
                `${server.id} · ${server.state} · ${server.availableTools}/${server.totalTools} tools`
              ),
            ),
            list(
              "Workspace tool permissions",
              snapshot.value.permissions.map((rule) =>
                `${rule.kind} · ${rule.allowAll ? "all" : rule.allows} allowed · ${
                  rule.denyAll ? "all" : rule.denies
                } denied`
              ),
            ),
            h("h3", "Plugins"),
            h("p", snapshot.value.pluginHostState),
            h(
              "ul",
              snapshot.value.plugins.map((entry) =>
                h("li", { key: entry.id }, [
                  button(`${entry.name} · ${entry.state}`, () =>
                    void run(async () => {
                      plugin.value = undefined;
                      plugin.value = await client.declaration(entry.id);
                    })),
                ])
              ),
            ),
          ]
          : null,
        plugin.value
          ? (() => {
            const selected = plugin.value;
            return h("section", { "aria-label": "Plugin declaration review" }, [
              h("h3", selected.name),
              h("p", `Proposed fingerprint ${selected.fingerprint}`),
              declaration("Proposed declaration", selected.proposed),
              h("p", `Approved fingerprint ${selected.approvedFingerprint ?? "None"}`),
              selected.approved ? declaration("Approved declaration", selected.approved) : null,
              selected.state === "PendingApproval"
                ? button("Approve this declaration", () => {
                  if (!confirm(`Approve the reviewed declaration for ${selected.name}?`)) return;
                  void run(async () => {
                    plugin.value = undefined;
                    plugin.value = await client.approve(selected);
                    snapshot.value = await client.status();
                  });
                })
                : null,
            ]);
          })()
          : null,
        files.value?.length
          ? h(
            "ul",
            files.value.map((entry) =>
              h("li", { key: entry.id }, [
                button(
                  `${entry.path} · run ${entry.runId.slice(0, 8)}${
                    entry.reverted ? " · reverted" : ""
                  }`,
                  () =>
                    void run(async () => {
                      file.value = undefined;
                      file.value = await client.review(entry.id);
                    }),
                ),
              ])
            ),
          )
          : files.value
          ? h("p", "No tracked edits are retained for this selection.")
          : null,
        file.value
          ? (() => {
            const review = file.value;
            return h("section", { "aria-label": "File change review" }, [
              h("h3", review.file.path),
              h("p", `Run ${review.file.runId}`),
              h("p", `${review.file.beforeRevision} → ${review.file.afterRevision}`),
              review.diff ? h("pre", review.diff) : null,
              review.diffTruncated ? h("p", "Diff preview is truncated.") : null,
              review.file.canRevert
                ? button("Revert this change", () => {
                  if (!confirm(`Restore the reviewed change to ${review.file.path}?`)) return;
                  void run(async () => {
                    const updated = await client.revert(review.file);
                    file.value = { ...review, file: updated };
                    files.value = files.value?.map((entry) =>
                      entry.id === updated.id ? updated : entry
                    );
                  });
                })
                : null,
            ]);
          })()
          : null,
      ]);
  },
});

import { defineComponent, h, onScopeDispose, type PropType, ref, shallowRef, watch } from "vue";
import {
  type DeclarationItem,
  type FileChange,
  type FileReview,
  managementClient,
  type ManagementRequest,
  type ManagementSnapshot,
  type PluginDeclaration,
} from "../../maieutics-frontend/frontendManagement.ts";
import {
  type BrowserMessage,
  defaultLocalizer,
  formatMessage,
  type Localizer,
} from "../localize.ts";
import { safeError } from "../session.ts";

export const ManagementPanel = defineComponent({
  props: {
    sessionId: { type: String, required: true },
    request: { type: Function as PropType<ManagementRequest>, required: true },
    mode: { type: String as PropType<"status" | "changes">, required: true },
    runId: String,
    localize: { type: Function as PropType<Localizer>, default: defaultLocalizer },
  },
  setup(props) {
    const owner = new AbortController();
    onScopeDispose(() => owner.abort());
    const client = () => managementClient(props.request, props.sessionId, owner.signal);
    const snapshot = shallowRef<ManagementSnapshot>();
    const plugin = shallowRef<PluginDeclaration>();
    const files = shallowRef<FileChange[]>();
    const file = shallowRef<FileReview>();
    const notice = ref<BrowserMessage>("");
    const busy = ref(false);
    let operationId = 0;
    const run = async (work: (activeClient: ReturnType<typeof client>) => Promise<void>) => {
      if (busy.value) return;
      const current = ++operationId;
      const activeClient = client();
      busy.value = true;
      notice.value = "";
      try {
        await work(activeClient);
      } catch (error) {
        if (!owner.signal.aborted && current === operationId) {
          notice.value = safeError(error);
        }
      } finally {
        if (current === operationId) busy.value = false;
      }
    };
    const reload = () => {
      operationId++;
      busy.value = false;
      snapshot.value = undefined;
      plugin.value = undefined;
      files.value = undefined;
      file.value = undefined;
      return run(async (activeClient) => {
        if (props.mode === "status") {
          snapshot.value = await activeClient.status();
          plugin.value = undefined;
        } else {
          files.value = await activeClient.changes(props.runId);
          file.value = undefined;
        }
      });
    };
    watch(
      [() => props.sessionId, () => props.mode, () => props.runId, () => props.request],
      () => void reload(),
      { immediate: true },
    );
    const button = (label: string, onClick: () => void) =>
      h("button", { type: "button", disabled: busy.value, onClick }, label);
    const list = (title: string, entries: string[]) =>
      h("section", [
        h("h3", title),
        entries.length
          ? h("ul", entries.map((entry) => h("li", entry)))
          : h("p", props.localize("none")),
      ]);
    const declaration = (title: string, entries: DeclarationItem[]) =>
      list(
        title,
        entries.map((entry) => [entry.kind, entry.name, entry.value].filter(Boolean).join(" · ")),
      );
    return () => {
      const t = props.localize;
      return h("section", {
        class: "mweb-management",
        "aria-label": props.mode === "status" ? t("kernelStatus") : t("fileChanges"),
      }, [
        h("h2", props.mode === "status" ? t("kernelStatus") : t("fileChanges")),
        button(t("refresh"), () => void reload()),
        busy.value ? h("p", { role: "status" }, t("loading")) : null,
        notice.value ? h("p", { role: "alert" }, formatMessage(t, notice.value)) : null,
        snapshot.value
          ? [
            h(
              "p",
              t(
                "configurationSummary",
                snapshot.value.configurationVersion,
                snapshot.value.reloadOutcome,
                snapshot.value.reloadAttempt,
              ),
            ),
            h(
              "p",
              t(
                "nextModelSummary",
                snapshot.value.profile.effectiveProfileId ?? t("unavailable"),
                snapshot.value.profile.overrideProfileId ?? t("defaultProfile"),
              ),
            ),
            h("p", snapshot.value.workspaceRoot),
            list(
              t("projects"),
              snapshot.value.projects.map((project) =>
                `${project.name} · ${project.state} · ${project.path}`
              ),
            ),
            list(
              t("mcpServers"),
              snapshot.value.mcp.map((server) =>
                t(
                  "mcpServerSummary",
                  server.id,
                  server.state,
                  server.availableTools,
                  server.totalTools,
                )
              ),
            ),
            list(
              t("workspaceToolPermissions"),
              snapshot.value.permissions.map((rule) =>
                t(
                  "permissionRuleSummary",
                  rule.kind,
                  rule.allowAll ? t("all") : rule.allows,
                  rule.denyAll ? t("all") : rule.denies,
                )
              ),
            ),
            h("h3", t("plugins")),
            h("p", snapshot.value.pluginHostState),
            h(
              "ul",
              snapshot.value.plugins.map((entry) =>
                h("li", { key: entry.id }, [
                  button(`${entry.name} · ${entry.state}`, () =>
                    void run(async (activeClient) => {
                      plugin.value = undefined;
                      plugin.value = await activeClient.declaration(entry.id);
                    })),
                ])
              ),
            ),
          ]
          : null,
        plugin.value
          ? (() => {
            const selected = plugin.value;
            return h("section", { "aria-label": t("pluginDeclarationReview") }, [
              h("h3", selected.name),
              h("p", t("proposedFingerprint", selected.fingerprint)),
              declaration(t("proposedDeclaration"), selected.proposed),
              h("p", t("approvedFingerprint", selected.approvedFingerprint ?? t("none"))),
              selected.approved ? declaration(t("approvedDeclaration"), selected.approved) : null,
              selected.state === "PendingApproval"
                ? button(t("approveDeclaration"), () => {
                  if (!confirm(t("confirmApproveDeclaration", selected.name))) return;
                  void run(async (activeClient) => {
                    plugin.value = await activeClient.approve(selected);
                    snapshot.value = await activeClient.status();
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
                  `${entry.path} · ${t("runLabel", entry.runId.slice(0, 8))}${
                    entry.reverted ? t("revertedSuffix") : ""
                  }`,
                  () =>
                    void run(async (activeClient) => {
                      file.value = undefined;
                      file.value = await activeClient.review(entry.id);
                    }),
                ),
              ])
            ),
          )
          : files.value
          ? h("p", t("noTrackedEdits"))
          : null,
        file.value
          ? (() => {
            const review = file.value;
            return h("section", { "aria-label": t("fileChangeReview") }, [
              h("h3", review.file.path),
              h("p", t("runLabel", review.file.runId)),
              h("p", `${review.file.beforeRevision} → ${review.file.afterRevision}`),
              review.diff ? h("pre", review.diff) : null,
              review.diffTruncated ? h("p", t("diffPreviewTruncated")) : null,
              review.file.canRevert
                ? button(t("revertChange"), () => {
                  if (!confirm(t("confirmRevertChange", review.file.path))) return;
                  void run(async (activeClient) => {
                    const updated = await activeClient.revert(review.file);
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
    };
  },
});

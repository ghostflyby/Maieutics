/// <reference path="../../vue-shims.d.ts" />
/// <reference lib="dom" />
/// <reference lib="dom.iterable" />
import { createApp, h, reactive, ref } from "vue";
import type {
  SessionsGroupBySetting,
  SessionsMethod,
  SessionsSnapshot,
  SessionsSortBy,
  SessionsStatus,
  SessionsViewConfig,
  SessionsViewEvent,
} from "../sessionsProtocol.ts";
import { computeCollapsedGroups } from "../sessionGroups.ts";
import SessionsApp from "./SessionsApp.vue";
import { localize } from "./localization.ts";

interface PersistedSidebarState {
  filter?: string;
  collapsed?: string[];
  expanded?: string[];
}

declare function acquireVsCodeApi(): {
  postMessage(value: unknown): void;
  getState(): PersistedSidebarState | undefined;
  setState(value: PersistedSidebarState): void;
};

const vscode = acquireVsCodeApi();
const config = JSON.parse(
  document.getElementById("configuration")!.textContent!,
) as SessionsViewConfig;
const owner = new AbortController();

const restored = vscode.getState();
const filter = ref(typeof restored?.filter === "string" ? restored.filter : "");
const explicitCollapsed = new Set<string>(
  Array.isArray(restored?.collapsed) ? restored.collapsed : [],
);
const explicitExpanded = new Set<string>(
  Array.isArray(restored?.expanded) ? restored.expanded : [],
);
const collapsed = ref<ReadonlySet<string>>(new Set(explicitCollapsed));

const state = reactive<SessionsSnapshot>({
  workspaceRoot: undefined,
  workspaceId: undefined,
  workspaceLabel: undefined,
  workspaceOwnershipSupported: true,
  scope: "all",
  scopeOptions: [],
  status: "active",
  groupBy: "time",
  groupBySetting: "auto",
  autoGroupBy: "time",
  sortBy: "lastActivity",
  creationTimeAvailable: false,
  totalCount: 0,
  loading: true,
  error: undefined,
  groups: [],
});

function persist() {
  vscode.setState({
    filter: filter.value,
    collapsed: [...explicitCollapsed],
    expanded: [...explicitExpanded],
  });
}

function recomputeCollapsed() {
  collapsed.value = computeCollapsedGroups(
    state.groups,
    explicitCollapsed,
    explicitExpanded,
    filter.value,
  );
}

function send(
  method: SessionsMethod,
  payload: {
    sessionId?: string;
    scope?: string;
    status?: SessionsStatus;
    groupBy?: SessionsGroupBySetting;
    sortBy?: SessionsSortBy;
  } = {},
) {
  vscode.postMessage({
    version: 1,
    generation: config.generation,
    method,
    ...payload,
  });
}

const appRoot = document.getElementById("sessions-app")!;
const app = createApp({
  render: () =>
    h(SessionsApp, {
      state,
      filter: filter.value,
      collapsed: collapsed.value,
      onFilter: (value: string) => {
        filter.value = value;
        recomputeCollapsed();
        persist();
      },
      onToggleGroup: (key: string, expanded: boolean) => {
        if (expanded) {
          explicitCollapsed.delete(key);
          explicitExpanded.add(key);
        } else {
          explicitExpanded.delete(key);
          explicitCollapsed.add(key);
        }
        recomputeCollapsed();
        persist();
      },
      onNew: () => send("new"),
      onSelect: (id: string, stored: boolean) =>
        send(stored ? "resume" : "open", { sessionId: id }),
      onSetScope: (scope: string) => send("setScope", { scope }),
      onSetStatus: (status: SessionsStatus) => send("setStatus", { status }),
      onSetGroupBy: (groupBy: SessionsGroupBySetting) => send("setGroupBy", { groupBy }),
      onSetSortBy: (sortBy: SessionsSortBy) => send("setSortBy", { sortBy }),
      onClearFilters: () => {
        filter.value = "";
        recomputeCollapsed();
        persist();
        send("clearFilters");
      },
      onRefresh: () => send("refresh"),
      onOpenTasks: () => send("openTasks"),
      onOpenPlugins: () => send("openPlugins"),
      onOpenProviders: () => send("openProviders"),
      onPin: (id: string) => send("pin", { sessionId: id }),
      onArchive: (id: string) => send("archive", { sessionId: id }),
      onDelete: (id: string) => send("delete", { sessionId: id }),
      onAssignWorkspace: (id: string) => send("assignWorkspace", { sessionId: id }),
      localize,
    }),
});
app.mount(appRoot);

globalThis.addEventListener("message", (event: MessageEvent<SessionsViewEvent>) => {
  const message = event.data;
  if (
    !message || message.version !== 1 || message.generation !== config.generation ||
    message.event !== "snapshot"
  ) return;
  state.workspaceRoot = message.state.workspaceRoot;
  state.workspaceId = message.state.workspaceId;
  state.workspaceLabel = message.state.workspaceLabel;
  state.workspaceOwnershipSupported = message.state.workspaceOwnershipSupported;
  state.scope = message.state.scope;
  state.scopeOptions = message.state.scopeOptions;
  state.status = message.state.status;
  state.groupBy = message.state.groupBy;
  state.groupBySetting = message.state.groupBySetting ?? message.state.groupBy;
  state.autoGroupBy = message.state.autoGroupBy;
  state.sortBy = message.state.sortBy;
  state.creationTimeAvailable = message.state.creationTimeAvailable;
  state.totalCount = message.state.totalCount;
  state.loading = message.state.loading;
  state.error = message.state.error;
  state.groups = message.state.groups;
  recomputeCollapsed();
}, { signal: owner.signal });

globalThis.addEventListener("pagehide", () => {
  app.unmount();
  owner.abort();
}, { once: true });

send("ready");

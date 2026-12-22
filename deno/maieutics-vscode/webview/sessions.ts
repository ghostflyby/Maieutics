/// <reference path="../../vue-shims.d.ts" />
/// <reference lib="dom" />
/// <reference lib="dom.iterable" />
import { createApp, h, reactive, ref } from "vue";
import type {
  SessionsMethod,
  SessionsSnapshot,
  SessionsStatus,
  SessionsViewConfig,
  SessionsViewEvent,
} from "../sessionsProtocol.ts";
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
  groupBy: "workspace",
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
  const next = new Set<string>();
  for (const group of state.groups) {
    if (explicitCollapsed.has(group.key)) next.add(group.key);
    else if (!explicitExpanded.has(group.key) && !group.defaultExpanded) next.add(group.key);
  }
  collapsed.value = next;
}

function send(
  method: SessionsMethod,
  payload: { sessionId?: string; scope?: string; status?: SessionsStatus } = {},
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
      onClearFilters: () => {
        filter.value = "";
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

/// <reference lib="deno.window" />

import { assert, assertEquals } from "@std/assert";
import {
  buildScopeOptions,
  computeCollapsedGroups,
  filterSessions,
  groupSessions,
  lineageDepths,
  matchesSessionScope,
  matchesSessionStatus,
  matchesWorkspace,
  mergeActiveSession,
  orderWithLineage,
  resolveGroupBy,
  sessionLabel,
  type SessionLike,
  sessionTimeBucket,
  sortSessions,
  workspaceGroupLabel,
  workspaceScopeDescription,
  workspaceScopeLabel,
} from "./sessionGroups.ts";

function session(overrides: Partial<SessionLike> = {}): SessionLike {
  return {
    id: "a1b2c3d4e5f6478890a1b2c3d4e5f6a7",
    turns: 3,
    lastActivityAt: "2026-09-08T10:00:00Z",
    ...overrides,
  };
}

Deno.test("sessionLabel falls back title, preview, then id prefix", () => {
  assertEquals(sessionLabel(session({ title: "Refactor vfs" })), "Refactor vfs");
  assertEquals(sessionLabel(session({ preview: "First question" })), "First question");
  assertEquals(sessionLabel(session()), "a1b2c3d4e5f6");
  const long = "x".repeat(80);
  assertEquals(
    sessionLabel(session({ preview: long })),
    `${"x".repeat(60)}…`,
  );
  // A title wins even when empty-ish preview exists; empty title falls through.
  assertEquals(sessionLabel(session({ title: "", preview: "preview text" })), "preview text");
  // Titles are stored verbatim and may carry newlines; labels stay single-line.
  assertEquals(sessionLabel(session({ title: "Fix the\nkernel  bug" })), "Fix the kernel bug");
  assertEquals(sessionLabel(session({ title: "  \n " })), "a1b2c3d4e5f6");
});

Deno.test("workspaceGroupLabel reduces a root to its basename", () => {
  assertEquals(workspaceGroupLabel("/Users/dev/repos/alpha"), "alpha");
  assertEquals(workspaceGroupLabel("C:\\dev\\repos\\beta\\"), "beta");
  assertEquals(workspaceGroupLabel("/"), "/");
});

Deno.test("matchesWorkspace normalizes separators and case", () => {
  assert(matchesWorkspace("/repos/alpha/", "/repos/alpha", false));
  assert(matchesWorkspace("/Repos/Alpha", "/repos/alpha", true));
  assert(!matchesWorkspace("/Repos/Alpha", "/repos/alpha", false));
  assert(!matchesWorkspace(undefined, "/repos/alpha", false));
});

Deno.test("scope and status intersect over stored and active candidates", () => {
  const rows: SessionLike[] = [
    session({ id: "active", archived: false, workspaceId: "file:///a" }),
    session({
      id: "archived",
      archived: true,
      pinned: true,
      workspaceId: "file:///a",
    }),
    session({ id: "other", workspaceId: "file:///b", workspaceLabel: "Beta" }),
    session({ id: "unassigned" }),
  ];
  assertEquals(
    filterSessions(rows, {
      scope: "current",
      status: "active",
      currentWorkspaceId: "file:///a",
    }).map((entry) => entry.id),
    ["active"],
  );
  assertEquals(
    filterSessions(rows, {
      scope: "all",
      status: "archived",
      currentWorkspaceId: "file:///a",
    }).map((entry) => entry.id),
    ["archived"],
  );
  assertEquals(
    filterSessions(rows, { scope: "workspace:file:///b", status: "all" })
      .map((entry) => entry.id),
    ["other"],
  );
  assertEquals(
    filterSessions(rows, { scope: "unassigned", status: "all" })
      .map((entry) => entry.id),
    ["unassigned"],
  );
  assert(matchesSessionStatus(rows[0], "active"));
  assert(!matchesSessionStatus(rows[1], "active"));
  assert(matchesSessionStatus(rows[1], "archived"));
  assert(matchesSessionScope(rows[1], "current", "file:///a"));
  assert(!matchesSessionScope(rows[1], "current", "file:///b"));
  assert(!matchesSessionScope(rows[2], "workspace:file:///a"));
});

Deno.test("scope choices list current, all, named workspaces, then unassigned", () => {
  const rows = [
    session({ workspaceId: "file:///current", workspaceLabel: "Current" }),
    session({ workspaceId: "file:///beta", workspaceLabel: "Beta" }),
    session({ workspaceId: "file:///alpha", workspaceLabel: "Alpha" }),
    session({ workspaceId: "file:///current", workspaceLabel: "Current" }),
  ];
  const options = buildScopeOptions(rows, "file:///current", {
    current: "Current workspace",
    all: "All workspaces",
    unassigned: "Unassigned",
    workspace: "Workspace",
  });
  assertEquals(options.map((option) => option.id), [
    "current",
    "all",
    "workspace:file:///alpha",
    "workspace:file:///beta",
    "unassigned",
  ]);
  assertEquals(options.map((option) => option.label), [
    "Current workspace",
    "All workspaces",
    "Alpha",
    "Beta",
    "Unassigned",
  ]);
  assertEquals(options[0].description, "/current");
  assertEquals(options[2].description, "/alpha");
  assertEquals(
    workspaceScopeDescription("vscode-remote://host/repo"),
    "vscode-remote://host/repo",
  );
  assertEquals(workspaceScopeLabel("file:///team/shared/repo"), "repo");
});

Deno.test("same-named workspaces keep distinguishing descriptions", () => {
  const rows = [
    session({
      id: "one",
      workspaceId: "file:///team-one/app",
      workspaceLabel: "app",
    }),
    session({
      id: "two",
      workspaceId: "file:///team-two/app",
      workspaceLabel: "app",
    }),
  ];
  const options = buildScopeOptions(rows, undefined);
  assertEquals(options.map((option) => option.label), [
    "All workspaces",
    "app",
    "app",
    "Unassigned",
  ]);
  assertEquals(options[1].description, "/team-one/app");
  assertEquals(options[2].description, "/team-two/app");
});

Deno.test("workspace descriptions keep file-server authority and literal percent names", () => {
  const rows = [
    session({
      id: "server-a",
      workspaceId: "file://server-a/share/project",
      workspaceLabel: "project",
    }),
    session({
      id: "server-b",
      workspaceId: "file://server-b/share/project",
      workspaceLabel: "project",
    }),
    session({
      id: "local",
      workspaceId: "file:///share/project",
      workspaceLabel: "project",
    }),
    session({
      id: "percent",
      workspaceId: "file:///repos/test%20project",
      workspaceLabel: "test%20project",
    }),
    session({
      id: "space",
      workspaceId: "file:///repos/test project",
      workspaceLabel: "test project",
    }),
  ];
  const options = buildScopeOptions(rows, undefined);
  const descriptions = new Map(options.map((option) => [option.id, option.description]));
  assertEquals(
    descriptions.get("workspace:file://server-a/share/project"),
    "//server-a/share/project",
  );
  assertEquals(
    descriptions.get("workspace:file://server-b/share/project"),
    "//server-b/share/project",
  );
  assertEquals(descriptions.get("workspace:file:///share/project"), "/share/project");
  assertEquals(
    workspaceScopeDescription("file:///repos/test%20project"),
    "/repos/test%20project",
  );
  assertEquals(workspaceScopeDescription("file:///repos/test project"), "/repos/test project");
  assertEquals(
    workspaceScopeDescription("vscode-remote://ssh-remote+host/repo"),
    "vscode-remote://ssh-remote+host/repo",
  );
});

Deno.test("workspace choices include workspaces that only hold archived sessions", () => {
  const rows = [
    session({
      id: "active",
      archived: false,
      workspaceId: "file:///active",
      workspaceLabel: "Active",
    }),
    session({
      id: "archived",
      archived: true,
      workspaceId: "file:///archived",
      workspaceLabel: "Archived only",
    }),
  ];
  const options = buildScopeOptions(rows, "file:///active");
  assert(
    options.some((option) =>
      option.id === "workspace:file:///archived" && option.label === "Archived only"
    ),
  );
});

Deno.test("live session metadata overrides cached retention in both directions", () => {
  const cached = session({
    id: "live",
    archived: true,
    pinned: true,
    title: "Cached title",
    workspaceId: "file:///old",
    workspaceLabel: "Old",
  });
  const cleared = mergeActiveSession(cached, {
    id: "live",
    turns: 4,
    title: "Live title",
    archived: false,
    pinned: false,
    workspaceId: "file:///new",
    workspaceLabel: "New",
  });
  assertEquals(cleared.archived, false);
  assertEquals(cleared.pinned, false);
  assertEquals(cleared.title, "Live title");
  assertEquals(cleared.workspaceId, "file:///new");
  assertEquals(cleared.workspaceLabel, "New");

  const unknown = mergeActiveSession(cached, { id: "live", turns: 4 });
  assertEquals(unknown.archived, true);
  assertEquals(unknown.pinned, true);
});

Deno.test("pinned matches lead once and workspace groups stay current-first", () => {
  const rows = [
    session({
      id: "pinned",
      pinned: true,
      workspaceId: "file:///a",
      lastActivityAt: "2026-01-01T00:00:00Z",
    }),
    session({
      id: "current-old",
      workspaceId: "file:///a",
      workspaceLabel: "Current",
      lastActivityAt: "2026-09-01T00:00:00Z",
    }),
    session({
      id: "other-new",
      workspaceId: "file:///b",
      workspaceLabel: "Other",
      lastActivityAt: "2026-09-08T00:00:00Z",
    }),
    session({ id: "none", lastActivityAt: "2026-09-09T00:00:00Z" }),
  ];
  const groups = groupSessions(rows, {
    scope: "all",
    status: "all",
    currentWorkspaceId: "file:///a",
    groupBy: "workspace",
    sortBy: "lastActivity",
    labels: { pinned: "Pinned", unassigned: "Unassigned" },
  });
  assertEquals(groups.map((group) => group.key), [
    "pinned",
    "workspace:file:///a",
    "workspace:file:///b",
    "workspace:__unassigned__",
  ]);
  assertEquals(groups[0].sessions.map((entry) => entry.id), ["pinned"]);
  assertEquals(
    groups.flatMap((group) => group.sessions).map((entry) => entry.id).sort(),
    rows.map((entry) => entry.id).sort(),
  );
  assert(groups[1].current);
  assertEquals(groups[3].label, "Unassigned");
});

Deno.test("sorting uses creation time when requested and falls back to activity", () => {
  const rows = [
    session({
      id: "a",
      createdAt: "2026-09-03T00:00:00Z",
      lastActivityAt: "2026-09-01T00:00:00Z",
    }),
    session({
      id: "b",
      createdAt: "2026-09-01T00:00:00Z",
      lastActivityAt: "2026-09-08T00:00:00Z",
    }),
    session({ id: "c", lastActivityAt: "2026-08-30T00:00:00Z" }),
  ];
  assertEquals(sortSessions(rows, "lastActivity").map((entry) => entry.id), ["b", "a", "c"]);
  assertEquals(sortSessions(rows, "createdAt").map((entry) => entry.id), ["a", "b", "c"]);
});

Deno.test("creation-time sorting also determines time group buckets", () => {
  const now = new Date(2026, 8, 8, 12, 0, 0);
  const local = (month: number, day: number) => new Date(2026, month, day, 8, 0, 0).toISOString();
  const rows = [
    session({
      id: "old-created-today-active",
      createdAt: local(5, 1),
      lastActivityAt: local(8, 8),
    }),
    session({
      id: "created-yesterday",
      createdAt: local(8, 7),
      lastActivityAt: local(8, 7),
    }),
  ];
  const groups = groupSessions(rows, {
    scope: "all",
    status: "active",
    groupBy: "time",
    sortBy: "createdAt",
    now,
  });
  assertEquals(groups.map((group) => group.key), ["time:yesterday", "time:older"]);
  assertEquals(groups[0].sessions.map((entry) => entry.id), ["created-yesterday"]);
  assertEquals(groups[1].sessions.map((entry) => entry.id), ["old-created-today-active"]);
});

Deno.test("local calendar buckets stay disjoint around day boundaries", () => {
  const now = new Date(2026, 8, 8, 12, 0, 0);
  const local = (year: number, month: number, day: number, hour = 0, minute = 0) =>
    new Date(year, month, day, hour, minute).toISOString();
  assertEquals(sessionTimeBucket(local(2026, 8, 8, 0, 0), now), "today");
  assertEquals(sessionTimeBucket(local(2026, 8, 7, 23, 59), now), "yesterday");
  assertEquals(sessionTimeBucket(local(2026, 8, 7, 0, 0), now), "yesterday");
  assertEquals(sessionTimeBucket(local(2026, 8, 6, 23, 59), now), "previous7");
  assertEquals(sessionTimeBucket(local(2026, 7, 31, 0, 0), now), "previous7");
  assertEquals(sessionTimeBucket(local(2026, 7, 30, 23, 59), now), "older");
  assertEquals(sessionTimeBucket(undefined, now), "older");

  const rows = [
    session({ id: "today", lastActivityAt: local(2026, 8, 8, 8) }),
    session({ id: "yesterday", lastActivityAt: local(2026, 8, 7, 8) }),
    session({ id: "week", lastActivityAt: local(2026, 8, 3, 8) }),
    session({ id: "old", lastActivityAt: local(2026, 7, 1, 8) }),
  ];
  const groups = groupSessions(rows, {
    scope: "all",
    status: "active",
    groupBy: "time",
    sortBy: "lastActivity",
    now,
  });
  assertEquals(groups.map((group) => group.key), [
    "time:today",
    "time:yesterday",
    "time:previous7",
    "time:older",
  ]);
  assertEquals(groups.map((group) => group.sessions.map((entry) => entry.id)), [
    ["today"],
    ["yesterday"],
    ["week"],
    ["old"],
  ]);
});

Deno.test("lineage stays adjacent and a filtered-out parent promotes its child", () => {
  const root = session({
    id: "root",
    lastActivityAt: "2026-09-01T00:00:00Z",
  });
  const branchOld = session({
    id: "branch-old",
    parentSessionId: root.id,
    lastActivityAt: "2026-09-02T00:00:00Z",
  });
  const branchNew = session({
    id: "branch-new",
    parentSessionId: root.id,
    lastActivityAt: "2026-09-05T00:00:00Z",
  });
  const grandchild = session({
    id: "grandchild",
    parentSessionId: branchOld.id,
    lastActivityAt: "2026-09-03T00:00:00Z",
  });
  const unrelated = session({
    id: "unrelated",
    lastActivityAt: "2026-09-04T00:00:00Z",
  });
  const ordered = orderWithLineage(
    [branchNew, unrelated, grandchild, branchOld, root],
    "lastActivity",
  );
  assertEquals(ordered.map((entry) => entry.id), [
    "unrelated",
    "root",
    "branch-new",
    "branch-old",
    "grandchild",
  ]);
  assertEquals(
    orderWithLineage([grandchild, branchOld], "lastActivity").map((entry) => entry.id),
    ["branch-old", "grandchild"],
  );
  const promoted = orderWithLineage(
    [grandchild, branchOld].filter((entry) => entry.id !== branchOld.id),
    "lastActivity",
  );
  assertEquals(promoted.map((entry) => entry.id), ["grandchild"]);

  const filtered = groupSessions([
    session({ id: "hidden-parent", archived: true, lastActivityAt: "2026-09-08T00:00:00Z" }),
    session({
      id: "visible-child",
      parentSessionId: "hidden-parent",
      archived: false,
      lastActivityAt: "2026-09-01T00:00:00Z",
    }),
  ], {
    scope: "all",
    status: "active",
    groupBy: "none",
    sortBy: "lastActivity",
  });
  assertEquals(filtered.length, 1);
  assertEquals(filtered[0].sessions.map((entry) => entry.id), ["visible-child"]);
});

Deno.test("orderWithLineage tolerates dangling parents", () => {
  const orphan = session({ id: "orphan000000000000000000000001", parentSessionId: "missing" });
  const ordered = orderWithLineage([orphan]);
  assertEquals(ordered.map((entry) => entry.id), [orphan.id]);
});

Deno.test("time grouping expands recent buckets and active older group by default", () => {
  const now = new Date(2026, 8, 8, 12, 0, 0);
  const local = (year: number, month: number, day: number) =>
    new Date(year, month, day, 8, 0, 0).toISOString();
  const rows = [
    session({ id: "today", lastActivityAt: local(2026, 8, 8) }),
    session({ id: "yesterday", lastActivityAt: local(2026, 8, 7) }),
    session({ id: "week", lastActivityAt: local(2026, 8, 3) }),
    session({ id: "old", lastActivityAt: local(2026, 7, 1) }),
  ];
  const groups = groupSessions(rows, {
    scope: "all",
    status: "active",
    groupBy: "time",
    sortBy: "lastActivity",
    now,
  });
  assertEquals(groups.map((group) => [group.key, group.kind, group.defaultExpanded]), [
    ["time:today", "time", true],
    ["time:yesterday", "time", true],
    ["time:previous7", "time", true],
    ["time:older", "time", false],
  ]);

  const withActiveOld = groupSessions(rows, {
    scope: "all",
    status: "active",
    activeSessionId: "old",
    groupBy: "time",
    sortBy: "lastActivity",
    now,
  });
  assertEquals(withActiveOld.at(-1)?.defaultExpanded, true);

  const onlyOld = groupSessions([rows[3]], {
    scope: "all",
    status: "active",
    groupBy: "time",
    sortBy: "lastActivity",
    now,
  });
  assertEquals(onlyOld[0]?.defaultExpanded, true);
});

Deno.test("workspace grouping disambiguates duplicates, respects sortBy, and expands sensibly", () => {
  const rows = [
    session({
      id: "cur",
      workspaceId: "file:///repos/current",
      workspaceLabel: "Old Label",
      createdAt: "2026-09-01T00:00:00Z",
      lastActivityAt: "2026-09-01T00:00:00Z",
    }),
    session({
      id: "dup-a",
      workspaceId: "file:///team-a/app",
      workspaceLabel: "app",
      createdAt: "2026-09-09T00:00:00Z",
      lastActivityAt: "2026-09-02T00:00:00Z",
    }),
    session({
      id: "dup-b",
      workspaceId: "file:///team-b/app",
      workspaceLabel: "app",
      createdAt: "2026-09-05T00:00:00Z",
      lastActivityAt: "2026-09-08T00:00:00Z",
    }),
    session({
      id: "no-label",
      workspaceId: "file:///repos/derived-name",
      createdAt: "2026-09-04T00:00:00Z",
      lastActivityAt: "2026-09-03T00:00:00Z",
    }),
    session({
      id: "unassigned-active",
      createdAt: "2026-09-02T00:00:00Z",
      lastActivityAt: "2026-09-02T00:00:00Z",
    }),
  ];
  const byCreated = groupSessions(rows, {
    scope: "all",
    status: "active",
    currentWorkspaceId: "file:///repos/current",
    currentWorkspaceLabel: "Live Current",
    activeSessionId: "unassigned-active",
    groupBy: "workspace",
    sortBy: "createdAt",
  });
  assertEquals(byCreated.map((group) => group.key), [
    "workspace:file:///repos/current",
    "workspace:file:///team-a/app",
    "workspace:file:///team-b/app",
    "workspace:file:///repos/derived-name",
    "workspace:__unassigned__",
  ]);
  assertEquals(byCreated[0].label, "Live Current");
  assertEquals(byCreated[0].description, undefined);
  assertEquals(byCreated[1].description, "/team-a/app");
  assertEquals(byCreated[2].description, "/team-b/app");
  assertEquals(byCreated[3].label, "derived-name");
  assertEquals(byCreated[3].description, undefined);
  assertEquals(byCreated[4].kind, "unassigned");
  assertEquals(byCreated.map((group) => group.defaultExpanded), [
    true,
    false,
    false,
    false,
    true,
  ]);

  const smallWorkspaceList = groupSessions(rows.slice(0, 3), {
    scope: "all",
    status: "active",
    currentWorkspaceId: "file:///repos/current",
    groupBy: "workspace",
    sortBy: "lastActivity",
  });
  assertEquals(smallWorkspaceList.map((group) => group.defaultExpanded), [true, true, true]);
});

Deno.test("lineageDepths computes visible branch nesting and handles promoted orphans and cycles", () => {
  const root = session({ id: "root" });
  const child = session({ id: "child", parentSessionId: "root" });
  const grandchild = session({ id: "grandchild", parentSessionId: "child" });
  const promoted = session({ id: "promoted", parentSessionId: "missing" });
  const cycleA = session({ id: "cycle-a", parentSessionId: "cycle-b" });
  const cycleB = session({ id: "cycle-b", parentSessionId: "cycle-a" });
  const depths = lineageDepths([root, child, grandchild, promoted, cycleA, cycleB]);
  assertEquals(depths.get("root"), 0);
  assertEquals(depths.get("child"), 1);
  assertEquals(depths.get("grandchild"), 2);
  assertEquals(depths.get("promoted"), 0);
  assert((depths.get("cycle-a") ?? -1) >= 0);
  assert((depths.get("cycle-b") ?? -1) >= 0);
});

Deno.test("resolveGroupBy falls back to time when workspace ownership is absent or unused", () => {
  const owned = [session({ id: "owned", workspaceId: "file:///repo" })];
  const unassigned = [session({ id: "legacy" })];
  assertEquals(resolveGroupBy("auto", "all", true, owned), "workspace");
  assertEquals(resolveGroupBy("auto", "all", true, unassigned), "time");
  assertEquals(resolveGroupBy("auto", "all", false, owned), "time");
  assertEquals(resolveGroupBy("auto", "current", true, owned), "time");
  assertEquals(resolveGroupBy("auto", "unassigned", true, owned), "time");
  assertEquals(resolveGroupBy("workspace", "all", false, unassigned), "workspace");
  assertEquals(resolveGroupBy("none", "all", true, owned), "none");

  const archivedOwnedOnly = [
    session({ id: "archived-owned", workspaceId: "file:///repo", archived: true }),
    session({ id: "active-unassigned", archived: false }),
  ];
  assertEquals(
    resolveGroupBy("auto", "all", true, archivedOwnedOnly, { status: "active" }),
    "time",
  );
  assertEquals(
    resolveGroupBy("auto", "all", true, archivedOwnedOnly, { status: "archived" }),
    "workspace",
  );
  assertEquals(
    resolveGroupBy("auto", "all", true, archivedOwnedOnly, { status: "all" }),
    "workspace",
  );

  const pinnedOwnedOnly = [
    session({ id: "pinned-owned", workspaceId: "file:///repo", pinned: true }),
    session({ id: "unpinned-unassigned" }),
  ];
  assertEquals(
    resolveGroupBy("auto", "all", true, pinnedOwnedOnly, { status: "active" }),
    "time",
  );
  assertEquals(
    resolveGroupBy("auto", "all", true, [...pinnedOwnedOnly, ...owned], { status: "active" }),
    "workspace",
  );
});

Deno.test("computeCollapsedGroups auto-expands default-collapsed groups while searching", () => {
  const groups = [
    { key: "time:today", defaultExpanded: true },
    { key: "time:older", defaultExpanded: false },
  ];
  const explicitCollapsed = new Set<string>(["time:today"]);
  const explicitExpanded = new Set<string>();
  assertEquals(
    [...computeCollapsedGroups(groups, explicitCollapsed, explicitExpanded, "")].sort(),
    ["time:older", "time:today"],
  );
  // Active search expands default-collapsed groups while respecting explicit collapses.
  assertEquals(
    [...computeCollapsedGroups(groups, explicitCollapsed, explicitExpanded, "needle")].sort(),
    ["time:today"],
  );
  assertEquals(
    [...computeCollapsedGroups(groups, new Set(), explicitExpanded, "needle")],
    [],
  );
  assertEquals(
    [...computeCollapsedGroups(groups, new Set(), new Set(["time:older"]), "")],
    [],
  );
});

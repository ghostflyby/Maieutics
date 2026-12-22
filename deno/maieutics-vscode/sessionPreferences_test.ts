import { assertEquals } from "@std/assert";
import { resolveSessionPreferences } from "./sessionPreferences.ts";

Deno.test("new windows use settings defaults with active sessions", () => {
  assertEquals(resolveSessionPreferences({}, {}), {
    scope: "current",
    status: "active",
    groupBy: "auto",
    sortBy: "lastActivity",
  });
  assertEquals(
    resolveSessionPreferences({
      scope: "all",
      status: "archived",
      groupBy: "workspace",
      sortBy: "createdAt",
    }, {}),
    {
      scope: "all",
      status: "archived",
      groupBy: "workspace",
      sortBy: "createdAt",
    },
  );
});

Deno.test("explicit workspace choices override defaults and legacy flags", () => {
  assertEquals(
    resolveSessionPreferences(
      {
        scope: "unassigned",
        status: "all",
        groupBy: "time",
        sortBy: "createdAt",
      },
      {
        scope: "workspace:file:///team/app",
        status: "archived",
        groupBy: "none",
        sortBy: "lastActivity",
      },
      { currentOnly: false, includeArchived: false },
    ),
    {
      scope: "workspace:file:///team/app",
      status: "archived",
      groupBy: "none",
      sortBy: "lastActivity",
    },
  );
});

Deno.test("legacy current-only and archived flags map to the new choices", () => {
  assertEquals(
    resolveSessionPreferences({}, {}, { currentOnly: true, includeArchived: true }),
    {
      scope: "current",
      status: "all",
      groupBy: "auto",
      sortBy: "lastActivity",
    },
  );
  assertEquals(
    resolveSessionPreferences({}, {}, { currentOnly: false, includeArchived: false }),
    {
      scope: "all",
      status: "active",
      groupBy: "auto",
      sortBy: "lastActivity",
    },
  );
});

Deno.test("invalid stored and default values fall back safely", () => {
  assertEquals(
    resolveSessionPreferences(
      { scope: "bogus", status: "pinned", groupBy: "bogus", sortBy: "bogus" },
      {
        scope: "workspace:",
        status: "bogus",
        groupBy: "bogus",
        sortBy: "bogus",
      },
    ),
    {
      scope: "current",
      status: "active",
      groupBy: "auto",
      sortBy: "lastActivity",
    },
  );
});

/// <reference lib="deno.window" />

import { assert, assertEquals, assertNotEquals } from "@std/assert";
import { createHash } from "node:crypto";
import {
  canonicalWorkspaceUri,
  editorWorkspaceAssociation,
  type WorkspaceUriLike,
} from "./workspaceIdentity.ts";

function uri(
  scheme: string,
  authority: string,
  path: string,
  extra: Pick<WorkspaceUriLike, "query" | "fragment"> = {},
): WorkspaceUriLike {
  return { scheme, authority, path, ...extra };
}

Deno.test("canonical workspace URIs omit credentials and normalize provider casing", () => {
  assertEquals(
    canonicalWorkspaceUri(uri("FILE", "user:secret@DIEGO.local", "/Users/Dev/Repo"), true),
    "file://diego.local/users/dev/repo",
  );
  assertEquals(
    canonicalWorkspaceUri(uri("file", "", "/Users/Dev/Repo"), false),
    "file:///Users/Dev/Repo",
  );
  assertEquals(
    canonicalWorkspaceUri(
      uri("vscode-remote", "SSH-Remote+Build", "/home/Dev/repo", { query: "q=1" }),
      false,
    ),
    "vscode-remote://ssh-remote+build/home/Dev/repo?q=1",
  );
  assertEquals(
    canonicalWorkspaceUri(
      uri("vscode-remote", "SSH-Remote+Build", "/home/Dev/repo"),
      true,
    ),
    "vscode-remote://ssh-remote+build/home/Dev/repo",
  );
  assertEquals(
    canonicalWorkspaceUri(uri("provider", "Server", "/projects/Foo"), true),
    "provider://server/projects/Foo",
  );
});

Deno.test("saved workspace identity survives folder changes and uses its label", () => {
  const saved = uri("file", "", "/Users/dev/team.code-workspace");
  const first = editorWorkspaceAssociation({
    workspaceFile: saved,
    name: "Team Workspace",
    workspaceFolders: [{ uri: uri("file", "", "/Users/dev/alpha") }],
  }, true);
  const changed = editorWorkspaceAssociation({
    workspaceFile: saved,
    name: "Renamed Display",
    workspaceFolders: [{ uri: uri("file", "", "/Users/dev/beta") }],
  }, true);
  assertEquals(first, {
    id: "file:///users/dev/team.code-workspace",
    label: "Team Workspace",
  });
  assertEquals(changed?.id, first?.id);
  assertEquals(changed?.label, "Renamed Display");
});

Deno.test("single folder identity uses the canonical folder URI", () => {
  assertEquals(
    editorWorkspaceAssociation({
      workspaceFolders: [{
        name: "Alpha",
        uri: uri("file", "dev@host", "/repos/Alpha"),
      }],
    }, false),
    { id: "file://host/repos/Alpha", label: "Alpha" },
  );
  assertEquals(
    editorWorkspaceAssociation({
      workspaceFolders: [{ uri: uri("file", "", "/repos/Alpha") }],
    }, true)?.id,
    "file:///repos/alpha",
  );
});

Deno.test("untitled multi-root sets sort distinct folders and change with membership", () => {
  const alpha = uri("file", "", "/repos/Alpha");
  const beta = uri("file", "", "/repos/Beta");
  const association = editorWorkspaceAssociation({
    workspaceFile: uri("untitled", "", "workspace-1"),
    name: "Multi Root",
    workspaceFolders: [{ uri: beta }, { uri: alpha }, { uri: uri("file", "", "/repos/Alpha") }],
  }, false);
  const reordered = editorWorkspaceAssociation({
    workspaceFolders: [{ uri: alpha }, { uri: beta }],
  }, false);
  const expected = createHash("sha256").update(
    JSON.stringify(["file:///repos/Alpha", "file:///repos/Beta"]),
    "utf8",
  ).digest("hex");
  assertEquals(association?.id, `workspace-set-sha256:${expected}`);
  assertEquals(association?.id.length, 85);
  assertEquals(association?.label, "Multi Root");
  assertEquals(reordered?.id, association?.id);

  const changed = editorWorkspaceAssociation({
    name: "Multi Root",
    workspaceFolders: [{ uri: alpha }],
  }, false);
  assertEquals(changed?.id, "file:///repos/Alpha");
});

Deno.test("sensitive URI query and fragment data is replaced by an irreversible digest", () => {
  const first = editorWorkspaceAssociation({
    workspaceFolders: [{
      uri: uri("provider", "server", "/tenant/repo", {
        query: "access_token=top-secret",
        fragment: "credential=also-secret",
      }),
    }],
  }, false);
  const differentQuery = editorWorkspaceAssociation({
    workspaceFolders: [{
      uri: uri("provider", "server", "/tenant/repo", {
        query: "access_token=another-secret",
        fragment: "credential=also-secret",
      }),
    }],
  }, false);
  const differentFragment = editorWorkspaceAssociation({
    workspaceFolders: [{
      uri: uri("provider", "server", "/tenant/repo", {
        query: "access_token=top-secret",
        fragment: "credential=different-secret",
      }),
    }],
  }, false);
  assert(first?.id.startsWith("workspace-sha256:"));
  assertEquals(first?.id.length, 81);
  assert(!first?.id.includes("secret"));
  assert(!first?.id.includes("token"));
  assert(!first?.id.includes("credential"));
  assertEquals(
    first?.id,
    editorWorkspaceAssociation({
      workspaceFolders: [{
        uri: uri("provider", "server", "/tenant/repo", {
          query: "access_token=top-secret",
          fragment: "credential=also-secret",
        }),
      }],
    }, false)?.id,
  );
  assertNotEquals(first?.id, differentQuery?.id);
  assertNotEquals(first?.id, differentFragment?.id);
});

Deno.test("unknown providers keep case-sensitive paths even on case-insensitive hosts", () => {
  const upper = editorWorkspaceAssociation({
    workspaceFolders: [{ uri: uri("provider", "server", "/projects/Foo") }],
  }, true);
  const lower = editorWorkspaceAssociation({
    workspaceFolders: [{ uri: uri("provider", "server", "/projects/foo") }],
  }, true);
  assertNotEquals(upper?.id, lower?.id);
  const fileUpper = editorWorkspaceAssociation({
    workspaceFolders: [{ uri: uri("file", "", "/Users/Dev/Repo") }],
  }, true);
  const fileLower = editorWorkspaceAssociation({
    workspaceFolders: [{ uri: uri("file", "", "/users/dev/repo") }],
  }, true);
  assertEquals(fileUpper?.id, fileLower?.id);
});

Deno.test("large multi-root workspaces use a bounded digest identity", () => {
  const folders = Array.from({ length: 120 }, (_, index) => ({
    uri: uri("file", "", `/repos/projects/with-a-long-name-${index}/${"x".repeat(80)}`),
  }));
  const association = editorWorkspaceAssociation({
    name: "Large Workspace",
    workspaceFolders: folders,
  }, false);
  assert(association !== undefined);
  assert(association.id.startsWith("workspace-set-sha256:"));
  assert(association.id.length <= 2048);
  assertEquals(association.id.length, 85);
  assertEquals(association.label, "Large Workspace");
  const reversed = editorWorkspaceAssociation({
    name: "Large Workspace",
    workspaceFolders: [...folders].reverse(),
  }, false);
  assertEquals(reversed?.id, association.id);
  const smaller = editorWorkspaceAssociation({
    name: "Large Workspace",
    workspaceFolders: folders.slice(1),
  }, false);
  assertNotEquals(smaller?.id, association.id);
});

Deno.test("native workspace filter entry requires the workspace scope context", async () => {
  const manifest = JSON.parse(
    await Deno.readTextFile(new URL("./package.json", import.meta.url)),
  ) as {
    contributes: { menus: { "view/title": { command: string; when?: string }[] } };
  };
  const entry = manifest.contributes.menus["view/title"].find((item) =>
    item.command === "maieutics.toggleCurrentWorkspaceFilter"
  );
  assertEquals(
    entry?.when,
    "view == maieutics.sessions && maieutics.workspaceScopeAvailable",
  );
});

Deno.test("empty windows have no editor workspace association", () => {
  assertEquals(editorWorkspaceAssociation({}, true), undefined);
  assertEquals(editorWorkspaceAssociation({ workspaceFolders: [] }, true), undefined);
});

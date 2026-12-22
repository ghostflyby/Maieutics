/// <reference lib="deno.window" />

import { assertEquals } from "@std/assert";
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
  assertEquals(association, {
    id: `workspace-set:${JSON.stringify(["file:///repos/Alpha", "file:///repos/Beta"])}`,
    label: "Multi Root",
  });
  assertEquals(reordered?.id, association?.id);

  const changed = editorWorkspaceAssociation({
    name: "Multi Root",
    workspaceFolders: [{ uri: alpha }],
  }, false);
  assertEquals(changed?.id, "file:///repos/Alpha");
});

Deno.test("empty windows have no editor workspace association", () => {
  assertEquals(editorWorkspaceAssociation({}, true), undefined);
  assertEquals(editorWorkspaceAssociation({ workspaceFolders: [] }, true), undefined);
});

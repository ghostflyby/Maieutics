/// <reference lib="deno.window" />

import { assert, assertEquals, assertNotEquals } from "@std/assert";
import { createHash } from "node:crypto";
import { editorWorkspaceAssociation, type WorkspaceUriLike } from "./workspaceIdentity.ts";

function uri(
  scheme: string,
  authority: string,
  path: string,
  extra: Pick<WorkspaceUriLike, "query" | "fragment"> = {},
): WorkspaceUriLike {
  return { scheme, authority, path, ...extra };
}

Deno.test("workspace identities omit credentials and normalize provider casing", () => {
  assertEquals(
    editorWorkspaceAssociation({
      workspaceFolders: [{
        uri: uri("FILE", "user:secret@DIEGO.local", "/Users/Dev/Repo"),
      }],
    }, true)?.id,
    "file://diego.local/users/dev/repo",
  );
  assertEquals(
    editorWorkspaceAssociation({
      workspaceFolders: [{ uri: uri("file", "", "/Users/Dev/Repo") }],
    }, false)?.id,
    "file:///Users/Dev/Repo",
  );
  assertEquals(
    editorWorkspaceAssociation({
      workspaceFolders: [{
        uri: uri("vscode-remote", "SSH-Remote+Build", "/home/Dev/repo"),
      }],
    }, true)?.id,
    "vscode-remote://ssh-remote+build/home/Dev/repo",
  );
  assertEquals(
    editorWorkspaceAssociation({
      workspaceFolders: [{ uri: uri("provider", "Server", "/projects/Foo") }],
    }, true)?.id,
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
    JSON.stringify([
      JSON.stringify(["file", "", "/repos/Alpha", "", ""]),
      JSON.stringify(["file", "", "/repos/Beta", "", ""]),
    ]),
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

Deno.test("credential rotation preserves workspace identity while resource parameters distinguish it", () => {
  const association = (query?: string, fragment?: string) =>
    editorWorkspaceAssociation({
      workspaceFolders: [{
        uri: uri("provider", "server", "/tenant/repo", { query, fragment }),
      }],
    }, false);
  const oldToken = association(
    "access_token=top-secret&branch=dev",
    "section=main&credential=also-secret",
  );
  const newToken = association(
    "access_token=new-secret&branch=dev",
    "section=main&credential=other-secret",
  );
  const reordered = association(
    "branch=dev&access_token=third-secret",
    "credential=fourth-secret&section=main",
  );
  const noCredentials = association("branch=dev", "section=main");
  assert(oldToken?.id.startsWith("workspace-sha256:"));
  assertEquals(oldToken?.id.length, 81);
  assert(!oldToken?.id.includes("secret"));
  assert(!oldToken?.id.includes("token"));
  assert(!oldToken?.id.includes("credential"));
  assertEquals(oldToken?.id, newToken?.id);
  assertEquals(oldToken?.id, reordered?.id);
  assertEquals(oldToken?.id, noCredentials?.id);

  const differentBranch = association(
    "access_token=top-secret&branch=prod",
    "section=main&credential=also-secret",
  );
  const differentSection = association(
    "access_token=top-secret&branch=dev",
    "section=docs&credential=also-secret",
  );
  assertNotEquals(oldToken?.id, differentBranch?.id);
  assertNotEquals(oldToken?.id, differentSection?.id);

  const credentialOnly = association("access_token=top-secret");
  const plain = association();
  assert(!credentialOnly?.id.includes("secret"));
  assertEquals(credentialOnly?.id, plain?.id);
  assertEquals(plain?.id, "provider://server/tenant/repo");
});

Deno.test("explicit credential names rotate without changing identity", () => {
  for (
    const name of [
      "access_token",
      "accessToken",
      "refresh_token",
      "id_token",
      "api_key",
      "api-key",
      "X-Amz-Signature",
      "X-Goog-Signature",
      "client_secret",
      "session_token",
      "security_token",
      "expires_at",
      "signature",
      "sig",
      "auth_token",
      "oauth_token",
      "password",
    ]
  ) {
    const oldValue = editorWorkspaceAssociation({
      workspaceFolders: [{
        uri: uri("provider", "server", "/repo", { query: `${name}=old-value` }),
      }],
    }, false);
    const newValue = editorWorkspaceAssociation({
      workspaceFolders: [{
        uri: uri("provider", "server", "/repo", { query: `${name}=new-value` }),
      }],
    }, false);
    assertEquals(oldValue?.id, newValue?.id, name);
    assert(!oldValue?.id.includes("value"), name);
  }
});

Deno.test("presigned URL rotation keeps identity while resource parameters distinguish it", () => {
  const association = (query: string) =>
    editorWorkspaceAssociation({
      workspaceFolders: [{ uri: uri("provider", "server", "/object", { query }) }],
    }, false)?.id;
  const awsOld = [
    "X-Amz-Algorithm=AWS4-HMAC-SHA256",
    "X-Amz-Credential=old-key%2F20260101%2Fus-east-1%2Fs3%2Faws4_request",
    "X-Amz-Date=20260101T000000Z",
    "X-Amz-Expires=900",
    "X-Amz-Security-Token=old-session-token",
    "X-Amz-SignedHeaders=host",
    "X-Amz-Signature=old-signature",
    "versionId=v1",
  ].join("&");
  const awsRotated = [
    "versionId=v1",
    "X-Amz-Signature=new-signature",
    "X-Amz-SignedHeaders=host",
    "X-Amz-Security-Token=new-session-token",
    "X-Amz-Expires=1800",
    "X-Amz-Date=20260202T010203Z",
    "X-Amz-Credential=new-key%2F20260202%2Fus-west-2%2Fs3%2Faws4_request",
    "X-Amz-Algorithm=AWS4-HMAC-SHA256",
  ].join("&");
  const googleOld = [
    "X-Goog-Algorithm=GOOG4-RSA-SHA256",
    "X-Goog-Credential=old%2F20260101%2Fstorage%2Fstorage.googleapis.com%2Fgoog4_request",
    "X-Goog-Date=20260101T000000Z",
    "X-Goog-Expires=300",
    "X-Goog-SignedHeaders=host",
    "X-Goog-Signature=old-signature",
    "generation=7",
  ].join("&");
  const googleRotated = [
    "generation=7",
    "X-Goog-Signature=new-signature",
    "X-Goog-SignedHeaders=host",
    "X-Goog-Expires=600",
    "X-Goog-Date=20260303T040506Z",
    "X-Goog-Credential=new%2F20260303%2Fstorage%2Fstorage.googleapis.com%2Fgoog4_request",
    "X-Goog-Algorithm=GOOG4-RSA-SHA256",
  ].join("&");

  assertEquals(association(awsOld), association(awsRotated));
  assertEquals(association(googleOld), association(googleRotated));
  assertNotEquals(
    association(awsOld),
    association(awsOld.replace("versionId=v1", "versionId=v2")),
  );
  assertNotEquals(
    association(googleOld),
    association(googleOld.replace("generation=7", "generation=8")),
  );
});

Deno.test("generic resource parameters remain part of workspace identity", () => {
  for (
    const [name, left, right] of [
      ["project_key", "alpha", "beta"],
      ["code", "draft", "published"],
      ["state", "active", "archived"],
      ["session", "one", "two"],
      ["key", "north", "south"],
      ["client_id", "app-a", "app-b"],
      ["monkey", "a", "b"],
      ["x-session-id", "first", "second"],
    ]
  ) {
    const first = editorWorkspaceAssociation({
      workspaceFolders: [{
        uri: uri("provider", "server", "/repo", { query: `${name}=${left}` }),
      }],
    }, false);
    const second = editorWorkspaceAssociation({
      workspaceFolders: [{
        uri: uri("provider", "server", "/repo", { query: `${name}=${right}` }),
      }],
    }, false);
    assertNotEquals(first?.id, second?.id, name);
    assert(first?.id.startsWith("workspace-sha256:"), name);
  }
});

Deno.test("structured URI serialization keeps field boundaries unambiguous", () => {
  const left = editorWorkspaceAssociation({
    workspaceFolders: [{
      uri: uri("provider", "server", "/repo", {
        query: "branch=dev",
        fragment: "main",
      }),
    }],
  }, false);
  const right = editorWorkspaceAssociation({
    workspaceFolders: [{
      uri: uri("provider", "server", "/repo?branch=dev", { fragment: "main" }),
    }],
  }, false);
  assertNotEquals(left?.id, right?.id);
});

Deno.test("overlong single-folder and saved-workspace identities fall back to a digest", () => {
  const longPath = `/repos/${"x".repeat(2100)}`;
  const folder = editorWorkspaceAssociation({
    workspaceFolders: [{ uri: uri("file", "", longPath) }],
  }, false);
  assert(folder?.id.startsWith("workspace-sha256:"));
  assertEquals(folder?.id.length, 81);
  const saved = editorWorkspaceAssociation({
    workspaceFile: uri("file", "", `${longPath}.code-workspace`),
  }, false);
  assert(saved?.id.startsWith("workspace-sha256:"));
  assertEquals(saved?.id.length, 81);
  assertNotEquals(
    saved?.id,
    editorWorkspaceAssociation({
      workspaceFile: uri("file", "", `${longPath}y.code-workspace`),
    }, false)?.id,
  );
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

Deno.test("session filter commands stay registered without duplicate title buttons", async () => {
  const manifest = JSON.parse(
    await Deno.readTextFile(new URL("./package.json", import.meta.url)),
  ) as {
    contributes: {
      commands: { command: string }[];
      menus: { "view/title": { command: string; when?: string; group?: string }[] };
    };
  };
  const title = manifest.contributes.menus["view/title"].filter((item) =>
    item.when === "view == maieutics.sessions"
  );
  const commands = new Set(manifest.contributes.commands.map((item) => item.command));
  assertEquals(commands.has("maieutics.toggleCurrentWorkspaceFilter"), true);
  assertEquals(commands.has("maieutics.toggleArchivedSessions"), true);
  for (
    const command of ["maieutics.toggleCurrentWorkspaceFilter", "maieutics.toggleArchivedSessions"]
  ) {
    assertEquals(title.some((item) => item.command === command), false);
  }
  for (const command of ["maieutics.newSession", "maieutics.refreshSessions"]) {
    const entry = title.find((item) => item.command === command);
    assertEquals(entry?.group?.startsWith("navigation"), true);
  }
  for (const command of ["maieutics.groupSessionsBy", "maieutics.sortSessionsBy"]) {
    assertEquals(title.some((item) => item.command === command), true);
  }
});

Deno.test("empty windows have no editor workspace association", () => {
  assertEquals(editorWorkspaceAssociation({}, true), undefined);
  assertEquals(editorWorkspaceAssociation({ workspaceFolders: [] }, true), undefined);
});

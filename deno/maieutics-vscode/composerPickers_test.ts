/// <reference lib="deno.ns" />
import { assert, assertEquals, assertRejects } from "@std/assert";
import type { FrontendClient } from "./client.ts";
import {
  assertContextSkillAvailable,
  ComposerPickerRegistry,
  discoverWithRetry,
  loadContextChoices,
  loadProfileChoices,
  type PickerLocalizer,
  refreshContextPrompt,
  validateContextChoice,
} from "./composerPickers.ts";
import { formatConversationMessage } from "../maieutics-ui/localization.ts";

const localize: PickerLocalizer = formatConversationMessage;

function profile(id: string, provider: string, model: string, selected = false) {
  return { id, provider, model, ...(selected ? { selected: true } : {}) };
}

function fakeClient(overrides: Partial<Record<keyof FrontendClient, unknown>> = {}) {
  return {
    profiles: () =>
      Promise.resolve([
        profile("default", "openai", "gpt-5", true),
        profile("fast", "openai", "gpt-5-mini"),
      ]),
    sessionInfo: () =>
      Promise.resolve({
        id: "a".repeat(32),
        turns: 0,
        persistenceEnabled: true,
        overrideProfileId: "fast",
        effectiveProfileId: "fast",
      }),
    skills: () =>
      Promise.resolve({
        skills: [{ name: "review", description: "Review code" }],
      }),
    prompts: () =>
      Promise.resolve({
        prompts: [
          {
            serverId: "docs",
            name: "draft",
            description: "Draft text",
            referencable: true,
            arguments: [{ name: "topic", required: true }],
          },
          {
            serverId: "docs",
            name: "hidden",
            referencable: false,
            arguments: [],
          },
        ],
      }),
    ...overrides,
  } as unknown as FrontendClient;
}

Deno.test("profile choices expose the current selection through opaque single-use tokens", async () => {
  const registry = new ComposerPickerRegistry();
  const client = fakeClient();
  const result = await loadProfileChoices(
    client,
    "a".repeat(32),
    registry,
    new AbortController().signal,
    localize,
  );
  assertEquals(result.status, "ready");
  assertEquals(result.choices.length, 3);
  assertEquals(result.choices[0].label, "Follow default · gpt-5");
  assertEquals(result.choices[0].current, false);
  assertEquals(result.choices[2].label, "gpt-5-mini");
  assertEquals(result.choices[2].current, true);
  assertEquals(result.currentLabel, "gpt-5-mini");
  const token = result.choices[2].token;
  assert(token !== "fast", "the token must not reveal the profile id");
  assert(!token.includes("fast"), "the token must stay opaque");
  assertEquals(
    registry.consume("profile", result.operationId ?? "", result.choices[0].token),
    { kind: "profile", profileId: null },
  );
  assertEquals(
    registry.consume("profile", "wrong-operation", token),
    undefined,
    "an operation mismatch must not consume another operation's token",
  );
  assertEquals(registry.consume("context", result.operationId ?? "", token), undefined);
  assertEquals(
    registry.consume("profile", result.operationId ?? "", token),
    { kind: "profile", profileId: "fast" },
  );
  assertEquals(
    registry.consume("profile", result.operationId ?? "", token),
    undefined,
    "duplicate consumption must not apply a selection twice",
  );
});

Deno.test("a new discovery invalidates earlier tokens for the same picker", async () => {
  const registry = new ComposerPickerRegistry();
  let sessionOverride: string | null = null;
  const client = fakeClient({
    sessionInfo: () =>
      Promise.resolve({
        id: "a".repeat(32),
        turns: 0,
        persistenceEnabled: true,
        overrideProfileId: sessionOverride,
        effectiveProfileId: sessionOverride ?? "default",
      }),
  });
  const first = await loadProfileChoices(
    client,
    "a".repeat(32),
    registry,
    new AbortController().signal,
    localize,
  );
  assertEquals(first.choices[0].current, true);
  sessionOverride = "fast";
  const second = await loadProfileChoices(
    client,
    "a".repeat(32),
    registry,
    new AbortController().signal,
    localize,
  );
  assertEquals(second.choices[2].current, true);
  assertEquals(
    registry.consume("profile", first.operationId ?? "", first.choices[0].token),
    undefined,
  );
  assertEquals(
    registry.consume("profile", second.operationId ?? "", second.choices[0].token),
    { kind: "profile", profileId: null },
  );
});

Deno.test("opening the other picker kind retires the previous surface's tokens", async () => {
  const registry = new ComposerPickerRegistry();
  const client = fakeClient();
  const profiles = await loadProfileChoices(
    client,
    "a".repeat(32),
    registry,
    new AbortController().signal,
    localize,
  );
  const contexts = await loadContextChoices(
    client,
    registry,
    new AbortController().signal,
    localize,
  );
  assertEquals(
    registry.consume("profile", profiles.operationId ?? "", profiles.choices[0].token),
    undefined,
    "the previous model operation must be retired when context opens",
  );
  assertEquals(
    registry.consume("context", contexts.operationId ?? "", contexts.choices[0].token),
    { kind: "file" },
  );
});

Deno.test("context choices include file, skills, and only referencable prompts", async () => {
  const registry = new ComposerPickerRegistry();
  const result = await loadContextChoices(
    fakeClient(),
    registry,
    new AbortController().signal,
    localize,
  );
  assertEquals(result.status, "ready");
  assertEquals(result.choices.map((choice) => choice.kind), ["file", "skill", "prompt"]);
  assertEquals(result.choices[0].label, "Select a file…");
  assertEquals(result.choices[1].label, "review");
  assertEquals(result.choices[2].label, "draft");
  assertEquals(result.choices[2].description, "docs");
  const file = registry.consume("context", result.operationId ?? "", result.choices[0].token);
  assertEquals(file, { kind: "file" });
  const skill = registry.consume("context", result.operationId ?? "", result.choices[1].token);
  assertEquals(skill, { kind: "skill", name: "review" });
  const prompt = registry.consume("context", result.operationId ?? "", result.choices[2].token);
  assertEquals(prompt?.kind, "prompt");
  if (prompt?.kind === "prompt") {
    assertEquals(prompt.prompt.name, "draft");
    assertEquals(prompt.prompt.serverId, "docs");
  }
});

Deno.test("discovery failures return the shared error state without issuing tokens", async () => {
  const registry = new ComposerPickerRegistry();
  const client = fakeClient({
    profiles: () => Promise.reject(new Error("model discovery failed")),
    prompts: () => Promise.reject(new Error("prompt catalog failed")),
  });
  const profiles = await loadProfileChoices(
    client,
    "a".repeat(32),
    registry,
    new AbortController().signal,
    localize,
  );
  assertEquals(profiles.status, "error");
  assertEquals(profiles.choices, []);
  assertEquals(profiles.message, "model discovery failed");
  const contexts = await loadContextChoices(
    client,
    registry,
    new AbortController().signal,
    localize,
  );
  assertEquals(contexts.status, "error");
  assertEquals(contexts.message, "prompt catalog failed");
});

Deno.test("discovery abort propagates instead of masquerading as an empty error state", async () => {
  const controller = new AbortController();
  const reason = new DOMException("closed", "AbortError");
  const client = fakeClient({
    profiles: (_signal?: AbortSignal) => {
      controller.abort(reason);
      return Promise.reject(reason);
    },
  });
  await assertRejects(
    () =>
      loadProfileChoices(
        client,
        "a".repeat(32),
        new ComposerPickerRegistry(),
        controller.signal,
        localize,
      ),
    DOMException,
    "closed",
  );
});

Deno.test("deferred discovery cannot register after a newer operation starts", async () => {
  const registry = new ComposerPickerRegistry();
  const pendingProfiles: ((profiles: ReturnType<typeof profile>[]) => void)[] = [];
  const client = fakeClient({
    profiles: () =>
      new Promise((resolve) => {
        pendingProfiles.push(resolve);
      }),
  });
  const sessionId = "a".repeat(32);
  const signal = new AbortController().signal;
  const catalogs: string[][] = [];
  const older = loadProfileChoices(client, sessionId, registry, signal, localize, (profiles) => {
    catalogs.push(profiles.map((item) => item.id));
  });
  const newer = loadProfileChoices(client, sessionId, registry, signal, localize, (profiles) => {
    catalogs.push(profiles.map((item) => item.id));
  });
  assertEquals(pendingProfiles.length, 2);
  pendingProfiles[1]([profile("newer", "openai", "gpt-5", true)]);
  const newerResult = await newer;
  assertEquals(newerResult.status, "ready");
  assertEquals(newerResult.choices[1].label, "gpt-5");
  pendingProfiles[0]([profile("older", "openai", "gpt-5")]);
  const olderResult = await older;
  assertEquals(olderResult.status, "stale");
  assertEquals(olderResult.choices, []);
  assertEquals(catalogs, [["newer"]], "stale discovery overwrote the profile cache");
  assertEquals(
    registry.consume("profile", newerResult.operationId ?? "", newerResult.choices[1].token),
    {
      kind: "profile",
      profileId: "newer",
    },
  );
});

Deno.test("quick pick discovery retry returns the final selection through the original call", async () => {
  let attempts = 0;
  const retryMessages: string[] = [];
  const result = await discoverWithRetry(
    () => {
      attempts++;
      return Promise.resolve(
        attempts === 1
          ? {
            status: "error" as const,
            choices: [],
            message: "discovery failed",
          }
          : {
            status: "ready" as const,
            operationId: "operation",
            choices: [{ token: "choice", kind: "skill" as const, label: "skill" }],
          },
      );
    },
    (message) => {
      retryMessages.push(message);
      return Promise.resolve(true);
    },
    new AbortController().signal,
    localize,
  );
  assertEquals(attempts, 2);
  assertEquals(retryMessages, ["discovery failed"]);
  assertEquals(result?.status, "ready");
  assertEquals(result?.choices[0].token, "choice");
});

Deno.test("quick pick discovery retry stops when the lifecycle signal retires", async () => {
  const controller = new AbortController();
  let attempts = 0;
  const result = await discoverWithRetry(
    () => {
      attempts++;
      controller.abort();
      return Promise.resolve({
        status: "error" as const,
        choices: [],
      });
    },
    () => Promise.resolve(true),
    controller.signal,
    localize,
  );
  assertEquals(attempts, 1);
  assertEquals(result, undefined);
});

Deno.test("host provider labels and selection errors pass through the host localizer", async () => {
  const calls: string[] = [];
  const translated: PickerLocalizer = (message, ...values) => {
    calls.push(message);
    return formatConversationMessage(message, ...values).replaceAll("Follow default", "DEFAULT");
  };
  const client = fakeClient({
    sessionInfo: () =>
      Promise.resolve({
        id: "a".repeat(32),
        turns: 0,
        persistenceEnabled: true,
        overrideProfileId: null,
        effectiveProfileId: "default",
      }),
  });
  const result = await loadProfileChoices(
    client,
    "a".repeat(32),
    new ComposerPickerRegistry(),
    new AbortController().signal,
    translated,
  );
  assertEquals(result.choices[0].label, "DEFAULT · gpt-5");
  let invalid: unknown;
  try {
    validateContextChoice({ kind: "skill", name: "Bad Name" }, (message) => {
      calls.push(message);
      return `localized:${message}`;
    });
  } catch (error) {
    invalid = error;
  }
  assert(invalid instanceof Error);
  assert(invalid.message.startsWith("localized:"));
  assertEquals(calls.length, 2);
});

Deno.test("context selection revalidates skills and current prompt definitions", async () => {
  const localize: PickerLocalizer = (message, ...values) =>
    formatConversationMessage(message, ...values);
  const present = fakeClient();
  await assertContextSkillAvailable(present, "review", new AbortController().signal, localize);
  const missing = fakeClient({
    skills: () => Promise.resolve({ skills: [] }),
  });
  await assertRejects(
    () => assertContextSkillAvailable(missing, "review", new AbortController().signal, localize),
    Error,
    "no longer available",
  );
  const current = {
    serverId: "docs",
    name: "draft",
    referencable: true,
    arguments: [{ name: "topic", required: true }],
  };
  const refreshed = await refreshContextPrompt(
    present,
    { ...current, arguments: [] },
    new AbortController().signal,
    localize,
  );
  assertEquals(refreshed.arguments, current.arguments);
  const removed = fakeClient({
    prompts: () =>
      Promise.resolve({
        prompts: [{ ...current, referencable: false }],
      }),
  });
  await assertRejects(
    () =>
      refreshContextPrompt(
        removed,
        current,
        new AbortController().signal,
        localize,
      ),
    Error,
    "no longer available",
  );
});

Deno.test("context selections are validated before they reach the composer", () => {
  assertEquals(
    validateContextChoice({ kind: "skill", name: "review" }, localize),
    { kind: "skill", name: "review" },
  );
  assertEquals(
    validateContextChoice(
      {
        kind: "prompt",
        serverId: "docs",
        name: "draft",
        arguments: { topic: "release" },
      },
      localize,
    ),
    {
      kind: "prompt",
      serverId: "docs",
      name: "draft",
      arguments: { topic: "release" },
    },
  );
  assertThrowsInvalidContext({ kind: "skill", name: "Bad Name" });
});

function assertThrowsInvalidContext(value: Parameters<typeof validateContextChoice>[0]) {
  let thrown: unknown;
  try {
    validateContextChoice(value, localize);
  } catch (error) {
    thrown = error;
  }
  assert(thrown instanceof Error);
  assertEquals((thrown as { code?: unknown }).code, "invalid_request");
}

Deno.test("context skill queries forward session scope to client.skills", async () => {
  const scopes: Array<{ sessionId?: string; workspaceRoot?: string } | undefined> = [];
  const client = fakeClient({
    skills: (
      _signal?: AbortSignal,
      scope?: { sessionId?: string; workspaceRoot?: string },
    ) => {
      scopes.push(scope);
      return Promise.resolve({ skills: [{ name: "review", description: "Review changes" }] });
    },
  });
  const scope = { sessionId: "session-42" };
  const choices = await loadContextChoices(
    client,
    new ComposerPickerRegistry(),
    new AbortController().signal,
    localize,
    scope,
  );
  assertEquals(choices.status, "ready");
  await assertContextSkillAvailable(
    client,
    "review",
    new AbortController().signal,
    localize,
    scope,
  );
  assertEquals(scopes, [scope, scope]);
});

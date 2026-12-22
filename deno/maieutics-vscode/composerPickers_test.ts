import { assert, assertEquals, assertRejects } from "@std/assert";
import type { FrontendClient } from "./client.ts";
import {
  ComposerPickerRegistry,
  loadContextChoices,
  loadProfileChoices,
  validateContextChoice,
} from "./composerPickers.ts";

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
  );
  assertEquals(first.choices[0].current, true);
  sessionOverride = "fast";
  const second = await loadProfileChoices(
    client,
    "a".repeat(32),
    registry,
    new AbortController().signal,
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

Deno.test("context choices include file, skills, and only referencable prompts", async () => {
  const registry = new ComposerPickerRegistry();
  const result = await loadContextChoices(
    fakeClient(),
    registry,
    new AbortController().signal,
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
  );
  assertEquals(profiles.status, "error");
  assertEquals(profiles.choices, []);
  assertEquals(profiles.message, "model discovery failed");
  const contexts = await loadContextChoices(
    client,
    registry,
    new AbortController().signal,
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
      ),
    DOMException,
    "closed",
  );
});

Deno.test("context selections are validated before they reach the composer", () => {
  assertEquals(
    validateContextChoice({ kind: "skill", name: "review" }),
    { kind: "skill", name: "review" },
  );
  assertEquals(
    validateContextChoice({
      kind: "prompt",
      serverId: "docs",
      name: "draft",
      arguments: { topic: "release" },
    }),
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
    validateContextChoice(value);
  } catch (error) {
    thrown = error;
  }
  assert(thrown instanceof Error);
  assertEquals((thrown as { code?: unknown }).code, "invalid_request");
}

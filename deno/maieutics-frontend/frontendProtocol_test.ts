import { assertEquals } from "@std/assert";
import {
  formatModelProfileDisplay,
  resolveDefaultModelProfileLabel,
  validateModelPickerBatch,
} from "./frontendProtocol.ts";

Deno.test("formatModelProfileDisplay uses model-first labels for synthetic and automatic profiles", () => {
  assertEquals(
    formatModelProfileDisplay({ id: "chatgpt", provider: "chatgpt", model: "gpt-6.3-astra" }),
    { label: "gpt-6.3-astra", detail: "chatgpt", inline: "gpt-6.3-astra · chatgpt" },
  );
  assertEquals(
    formatModelProfileDisplay({
      id: "@chatgpt/gpt-6.2-sol",
      provider: "chatgpt",
      model: "gpt-6.2-sol",
    }),
    { label: "gpt-6.2-sol", detail: "chatgpt", inline: "gpt-6.2-sol · chatgpt" },
  );
});

Deno.test("resolveDefaultModelProfileLabel prefers global selected profile over session override", () => {
  const profiles = [
    { id: "chatgpt", provider: "chatgpt", model: "gpt-6.3-astra", selected: true },
    { id: "@chatgpt/gpt-6.2-sol", provider: "chatgpt", model: "gpt-6.2-sol", selected: false },
  ];

  // Even when the session overrides to gpt-6.2-sol, "Follow default" points to global default gpt-6.3-astra.
  assertEquals(
    resolveDefaultModelProfileLabel(profiles, "@chatgpt/gpt-6.2-sol"),
    "gpt-6.3-astra",
  );

  // Fallback to provided ID only when catalog has no selected marker (older server).
  assertEquals(
    resolveDefaultModelProfileLabel(
      [{ id: "@openai/gpt-5", provider: "OpenAI", model: "gpt-5" }],
      "@openai/gpt-5",
    ),
    "gpt-5",
  );
});

Deno.test("validateModelPickerBatch enforces case-insensitive uniqueness across existing and batch IDs", () => {
  assertEquals(
    validateModelPickerBatch(["default", "chatgpt"], [
      { model: "claude-4", existingProfileId: null, profileId: "DEFAULT", selected: true },
    ]),
    { ok: false, kind: "existing_conflict", profileId: "DEFAULT" },
  );

  assertEquals(
    validateModelPickerBatch(["chatgpt"], [
      { model: "gpt-5", existingProfileId: null, profileId: "ChatGPT", selected: true },
    ]),
    { ok: false, kind: "existing_conflict", profileId: "ChatGPT" },
  );

  assertEquals(
    validateModelPickerBatch(["default"], [
      { model: "model-a", existingProfileId: null, profileId: "fast", selected: true },
      { model: "model-b", existingProfileId: null, profileId: "FAST", selected: true },
    ]),
    { ok: false, kind: "duplicate_in_batch", profileId: "FAST" },
  );

  assertEquals(
    validateModelPickerBatch([], [
      { model: "model-a", existingProfileId: null, profileId: "   ", selected: true },
    ]),
    { ok: false, kind: "empty_id", model: "model-a" },
  );

  assertEquals(
    validateModelPickerBatch(["default", "old-id"], [
      { model: "old-model", existingProfileId: "old-id", profileId: "old-id", selected: false },
      { model: "new-model", existingProfileId: null, profileId: "OLD-ID", selected: true },
    ]),
    { ok: true },
  );
});

import { assertEquals, assertThrows } from "@std/assert";
import {
  InputCapacityError,
  isCommandInput,
  pluginCommandInput,
  readStructuredInput,
} from "./frontendInput.ts";

Deno.test("only complete kernel command leaders bypass ordinary structured submission", () => {
  for (
    const prefix of [
      "mcp",
      "model",
      "permissions",
      "plugin",
      "session",
      "status",
      "workspace",
      "maieutics",
    ]
  ) {
    assertEquals(isCommandInput(`  %${prefix.toUpperCase()}\tlist`), true, prefix);
    assertEquals(isCommandInput(`%${prefix}`), true, prefix);
    assertEquals(isCommandInput(`%${prefix}-example`), false, prefix);
  }
  for (
    const text of ["%-encoded URLs [literal](skill://absent)", "%unknown", "%", "prose %model"]
  ) {
    assertEquals(isCommandInput(text), false, text);
  }
  for (
    const prefix of [
      "compact",
      "mcp",
      "model",
      "permissions",
      "plugin",
      "session",
      "status",
      "workspace",
    ]
  ) {
    assertEquals(isCommandInput(`  /${prefix.toUpperCase()}\tlist`), true, prefix);
    assertEquals(isCommandInput(`/${prefix}`), true, prefix);
    assertEquals(isCommandInput(`/${prefix}-example`), false, prefix);
  }
  assertEquals(isCommandInput("/maieutics"), false);
});

Deno.test("oversized recoverable drafts have a recognizable local rejection", () => {
  assertEquals(readStructuredInput({ text: "x".repeat(32_000) }).text.length, 32_000);
  for (const size of [32_001, 64_000]) {
    assertThrows(() => readStructuredInput({ text: "x".repeat(size) }), InputCapacityError);
  }
  assertThrows(
    () =>
      readStructuredInput({
        text: "x".repeat(25_000),
        context: [{
          kind: "prompt",
          serverId: "srv",
          name: "ask",
          arguments: { body: "y".repeat(7_000) },
        }],
      }),
    InputCapacityError,
  );
  assertEquals(
    readStructuredInput({
      text: "x",
      context: [{
        kind: "prompt",
        serverId: "s",
        name: "p",
        arguments: { escaped: '"'.repeat(31_000) },
      }],
    }).context?.length,
    1,
  );
  assertEquals(
    readStructuredInput({ text: "hi", context: null as unknown as undefined }).context,
    [],
  );
  assertThrows(() =>
    readStructuredInput({
      text: "hi",
      context: [{
        kind: "object",
        sha256: { toString: () => "a".repeat(64) },
        mediaType: "text/plain",
        name: "a.txt",
      }],
    })
  );
});

Deno.test("command token whitespace agrees with the kernel for NEL and BOM", () => {
  assertEquals(isCommandInput("\u0085%model\u0085current"), true);
  assertEquals(isCommandInput("\ufeff%model current"), false);
  assertEquals(isCommandInput("%model\ufeffcurrent"), false);
});

Deno.test("plugin attachments retain only their selected provider, name and session reference", () => {
  const selected = {
    kind: "plugin" as const,
    provider: "issues",
    name: "123",
    reference: "a".repeat(64),
  };
  const value = readStructuredInput({ text: "", context: [{ ...selected, text: "untrusted" }] });
  assertEquals(value.context, [selected]);
  assertThrows(() =>
    readStructuredInput({ text: "", context: [{ ...selected, reference: "short" }] })
  );
});

Deno.test("active-turn dispatch queries only complete command leaders", async () => {
  const complete = (leader: string) => {
    assertEquals(leader, "/review");
    return Promise.resolve({ matches: ["/review"], tokenStart: 0, tokenEnd: leader.length });
  };
  assertEquals(await pluginCommandInput("/review private arguments", complete), true);
  assertEquals(await pluginCommandInput("message", complete), false);
  assertEquals(await pluginCommandInput("/home/project", complete), false);
  assertEquals(
    await pluginCommandInput(
      "/review",
      () => Promise.resolve({ matches: ["/reviewer"], tokenStart: 0, tokenEnd: 7 }),
    ),
    false,
  );
});

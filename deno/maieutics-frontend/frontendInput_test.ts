import { assertEquals, assertThrows } from "@std/assert";
import { InputCapacityError, isCommandInput, readStructuredInput } from "./frontendInput.ts";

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
});

Deno.test("oversized recoverable drafts have a recognizable local rejection", () => {
  assertEquals(readStructuredInput({ text: "x".repeat(32_000) }).text.length, 32_000);
  for (const size of [32_001, 64_000]) {
    assertThrows(() => readStructuredInput({ text: "x".repeat(size) }), InputCapacityError);
  }
});

Deno.test("command token whitespace agrees with the kernel for NEL and BOM", () => {
  assertEquals(isCommandInput("\u0085%model\u0085current"), true);
  assertEquals(isCommandInput("\ufeff%model current"), false);
  assertEquals(isCommandInput("%model\ufeffcurrent"), false);
});

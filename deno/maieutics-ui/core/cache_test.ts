import { assertEquals, assertThrows } from "@std/assert";
import { TextCache } from "./cache.ts";
import { ConversationError, textBytes } from "./types.ts";

Deno.test("append accounts for mixed UTF-8 and split pairs without scanning pins", () => {
  const cache = new TextCache(2048);
  const presentation = { version: 1 as const, kind: "assistant" };
  const pins = () => {
    throw new Error("unnecessary pin scan");
  };
  cache.put("0", "", pins, presentation);
  let text = "";
  for (const [index, delta] of ["abc", "中文", "\uD83D", "\uDE80", "x"].entries()) {
    text += delta;
    assertEquals(cache.append(String(index), String(index + 1), delta, pins), true);
    assertEquals(cache.bytes, textBytes(text) + textBytes(JSON.stringify(presentation)));
    assertEquals(cache.size, 1);
  }
  assertEquals(cache.content("5"), { text, presentation });
});

Deno.test("failed append preserves the base revision and pinned entries", () => {
  const cache = new TextCache(6);
  cache.put("a", "a", new Set());
  cache.put("b", "b", new Set());
  assertThrows(() => cache.append("a", "c", "yy", () => new Set(["b"])), ConversationError);
  assertEquals(cache.get("a"), "a");
  assertEquals(cache.get("b"), "b");
  assertEquals(cache.bytes, 4);
});

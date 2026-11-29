/// <reference lib="deno.ns" />
/// <reference lib="es2024.promise" />
import { assertEquals, assertRejects } from "@std/assert";
import { waitForStartup } from "./startupWait.ts";

Deno.test("a form wait aborts before shared client startup completes", async () => {
  const startup = Promise.withResolvers<string>();
  const lifetime = new AbortController();
  const waiting = waitForStartup(startup.promise, lifetime.signal);
  const rejected = assertRejects(() => waiting, DOMException, "form retired");
  lifetime.abort(new DOMException("form retired", "AbortError"));
  await rejected;
  startup.resolve("shared client remains owned");
  assertEquals(await startup.promise, "shared client remains owned");
});

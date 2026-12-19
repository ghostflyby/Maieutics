import { assertEquals, assertRejects } from "@std/assert";
import { createOutputRenderer, renderTurn } from "./mod.ts";
import { OutputRenderingBridge } from "./bridge.ts";

Deno.test("standalone imports and scope disposal require no DOM, VS Code or transport globals", async () => {
  const sent: unknown[] = [];
  const client = createOutputRenderer({ sendMessage: (message) => sent.push(message) });
  await client.receive({ source: "unknown" });
  client.disposeOutput("absent");
  client.dispose();
  client.dispose();
  await client.receive({ source: "maieutics-output", type: "rendered", requestId: "late" });
  await assertRejects(
    () => client.render({ id: "closed", kind: "turn", value: {} }, {} as HTMLElement),
    DOMException,
  );
  assertEquals(sent, []);
});

Deno.test("standalone timeline helpers keep untrusted content inert without a host Markdown service", () => {
  const html = renderTurn({ text: "<script>alert(1)</script>" });
  assertEquals(html.includes("<script>"), false);
  assertEquals(html.includes("&lt;script&gt;"), true);
});

Deno.test("timeline markup escapes translated labels and preserves tool data", () => {
  const html = renderTurn(
    { tools: [{ status: "ok", tool: "tool_name", arguments: { raw: "original" } }] },
    undefined,
    (message: string) => message === "Arguments" ? "<localized>" : message,
  );
  assertEquals(html.includes('<div class="detail-label">&lt;localized&gt;</div>'), true);
  assertEquals(html.includes("&quot;raw&quot;: &quot;original&quot;"), true);
});

Deno.test("assistant render requests carry their host-owned reply identity to the renderer", async () => {
  const received: Array<string | undefined> = [];
  const bridge = new OutputRenderingBridge({
    render(documentId, _text, _signal, _template, _vue, _assistant, _progressive, replyId) {
      received.push(replyId);
      return Promise.resolve({ version: 1, documentId, html: "<p>Reply</p>", css: "" });
    },
    post: () => Promise.resolve(),
    log: () => {},
  });
  try {
    await bridge.handle({
      source: "maieutics-output",
      type: "render",
      requestId: "assistant-1",
      documentId: "assistant",
      text: "<p>Reply</p>",
      assistant: true,
      replyId: "reply1",
    }, { waitForIdle: true });
    await bridge.handle({
      source: "maieutics-output",
      type: "render",
      requestId: "assistant-2",
      documentId: "assistant-two",
      text: "<p>Reply</p>",
      replyId: "reply1",
    }, { waitForIdle: true });
    assertEquals(received, ["reply1"]);
  } finally {
    await bridge.dispose();
  }
});

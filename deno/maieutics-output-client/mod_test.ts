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

Deno.test("tool presentation markup renders summary, badge, blocks and a raw JSON toggle", () => {
  const html = renderTurn({
    tools: [{
      status: "ok",
      tool: "analyze",
      arguments: { path: "a" },
      result: { status: "ok", value: 1 },
      presentation: {
        version: 1,
        summary: "Trace complete",
        badge: { label: "ok", tone: "success" },
        blocks: [
          { kind: "keyValue", items: [{ key: "count", value: "3" }] },
          { kind: "table", columns: ["a", "b"], rows: [["1", "2"]] },
          { kind: "diff", path: "x.ts", unified: "@@ -1 +1 @@\n-a\n+b\n" },
          { kind: "code", language: "ts", code: "const x = 1;" },
        ],
      },
    }],
  });
  assertEquals(html.includes("Trace complete"), true);
  assertEquals(html.includes("presentation-badge tone-success"), true);
  assertEquals(html.includes("<dt>count</dt><dd>3</dd>"), true);
  assertEquals(html.includes("<table><thead><tr><th>a</th><th>b</th></tr>"), true);
  assertEquals(html.includes("diffline add"), true);
  assertEquals(html.includes("const x = 1;"), true);
  assertEquals(html.includes("tool-raw"), true);
});

import { assertEquals } from "@std/assert";
import { fetchDiagnosticText } from "./fetchDiagnostics.ts";
import { formatConversationMessage } from "../localization.ts";

Deno.test("fetch rows preserve both bounds, media type and legacy truncation", () => {
  const fetch = {
    contentType: "text/html",
    truncated: true,
    bodyTruncated: true,
    contentTruncated: true,
  };
  assertEquals(
    fetchDiagnosticText(fetch, formatConversationMessage),
    "text/html · Response byte limit reached · Extracted text limit reached",
  );
  const legacy = { ...fetch, bodyTruncated: false, contentTruncated: false };
  assertEquals(
    fetchDiagnosticText(legacy, formatConversationMessage),
    "text/html · Fetch output was truncated",
  );
  assertEquals(
    fetchDiagnosticText({ ...legacy, truncated: false }, formatConversationMessage),
    "text/html",
  );
  assertEquals(fetchDiagnosticText(undefined, formatConversationMessage), undefined);
});

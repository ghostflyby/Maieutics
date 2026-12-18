/// <reference lib="deno.ns" />
import { assertEquals, assertRejects } from "@std/assert";
import { AttachmentUploads } from "./attachmentUploads.ts";

Deno.test("upload grants are view-bound and revocation joins outstanding admission", async () => {
  const owner = new AbortController();
  const issued = Promise.withResolvers<string>();
  const started = Promise.withResolvers<string>();
  const revoked: string[] = [];
  const client = {
    baseUrl: "http://127.0.0.1:1234",
    issueUpload(session: string, view: string) {
      started.resolve(session + view);
      return issued.promise;
    },
    revokeUploads(session: string, view: string) {
      revoked.push(session + view);
      return Promise.resolve();
    },
  };
  const uploads = new AttachmentUploads({
    sessionId: "session",
    client: () => Promise.resolve(client),
    signal: owner.signal,
    externalUri: (url) => Promise.resolve(url.replace(client.baseUrl, "https://remote.example")),
  });
  assertEquals(await uploads.uploadSource(), "https://remote.example");
  const result = uploads.offerUpload(owner.signal);
  const key = await started.promise;
  owner.abort();
  const closed = uploads.dispose();
  issued.resolve("unused");
  await assertRejects(() => result);
  await Promise.all([closed, uploads.dispose()]);
  assertEquals(revoked, [key]);
});

Deno.test("upload URLs never carry credentials or grants", async () => {
  const owner = new AbortController();
  const client = {
    baseUrl: "http://localhost:3000",
    issueUpload: () => Promise.resolve("one-use"),
    revokeUploads: () => Promise.resolve(),
  };
  const options = {
    sessionId: "session",
    client: () => Promise.resolve(client),
    signal: owner.signal,
  };
  const uploads = new AttachmentUploads({ ...options, externalUri: (url) => Promise.resolve(url) });
  await uploads.uploadSource();
  assertEquals(await uploads.offerUpload(owner.signal), {
    url: "http://localhost:3000/attachment-upload",
    grant: "one-use",
  });
  await uploads.dispose();
  for (
    const url of [
      "http://remote.example",
      "https://localhost/?token=secret",
      "https://user@localhost/",
    ]
  ) {
    const bad = new AttachmentUploads({ ...options, externalUri: () => Promise.resolve(url) });
    await assertRejects(() => bad.uploadSource());
    await bad.dispose();
  }
});

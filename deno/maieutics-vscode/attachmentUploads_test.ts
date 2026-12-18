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
  const { url, grant } = await uploads.offerUpload(owner.signal);
  assertEquals({ url, grant }, {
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

Deno.test("a cancelled issue revokes only that attempt even if a grant arrives late", async () => {
  const started = Promise.withResolvers<AbortSignal>();
  const late = Promise.withResolvers<string>();
  const attempts: string[] = [];
  const revoked: (string | undefined)[] = [];
  const client = {
    baseUrl: "http://localhost:3000",
    issueUpload(_session: string, _view: string, signal: AbortSignal, attempt: string) {
      attempts.push(attempt);
      if (attempts.length === 1) {
        started.resolve(signal);
        return late.promise;
      }
      return Promise.resolve("other");
    },
    revokeUploads(_session: string, _view: string, _signal: AbortSignal, attempt?: string) {
      revoked.push(attempt);
      return Promise.resolve();
    },
  };
  const owner = new AbortController(), caller = new AbortController();
  const uploads = new AttachmentUploads({
    sessionId: "session",
    client: () => Promise.resolve(client),
    signal: owner.signal,
    externalUri: (url) => Promise.resolve(url),
  });
  await uploads.uploadSource();
  const pending = uploads.offerUpload(caller.signal);
  const signal = await started.promise;
  const other = await uploads.offerUpload(owner.signal);
  caller.abort();
  late.resolve("unused");
  await assertRejects(() => pending);
  assertEquals(signal.aborted, true);
  assertEquals(revoked, [attempts[0]]);
  assertEquals(other.grant, "other");
  await uploads.dispose();
  assertEquals(revoked, [attempts[0], undefined]);
});

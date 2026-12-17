import { assertEquals, assertThrows } from "@std/assert";
import {
  AdmissionRejectedError,
  AdmissionTimeoutError,
  answerAdmission,
  createAdmissionMailbox,
  waitForAdmission,
} from "./admission.ts";

Deno.test("admission mailbox accepts synchronously", () => {
  const mailbox = createAdmissionMailbox();
  answerAdmission(mailbox, () => undefined);
  assertEquals(waitForAdmission(mailbox, 1), { status: "accepted" });
});

Deno.test("admission mailbox carries rejection reason", () => {
  const mailbox = createAdmissionMailbox();
  answerAdmission(mailbox, () => "duplicate root");
  const verdict = waitForAdmission(mailbox, 1);
  assertEquals(verdict.status, "rejected");
  assertEquals(verdict.errorMessage, "duplicate root");
});

Deno.test("admission timeout is observable and typed", () => {
  const mailbox = createAdmissionMailbox();
  assertEquals(waitForAdmission(mailbox, 1).status, "timeout");
  assertThrows(() => {
    throw new AdmissionRejectedError("duplicate root");
  }, AdmissionRejectedError);
  assertThrows(() => {
    throw new AdmissionTimeoutError("timed out");
  }, AdmissionTimeoutError);
});

Deno.test("rejection fields use consecutive byte lengths without splitting UTF-8", () => {
  const mailbox = createAdmissionMailbox();
  const error = new Error("界".repeat(1500));
  error.name = "n".repeat(255) + "界";
  answerAdmission(mailbox, () => {
    throw error;
  });
  assertEquals([...new Int32Array(mailbox.sab, 0, 3)], [2, 255, 3840]);
  assertEquals(waitForAdmission(mailbox, 0), {
    status: "rejected",
    errorName: "n".repeat(255),
    errorMessage: "界".repeat(1280),
  });
});

Deno.test("an unknown admission state never grants permission", () => {
  const mailbox = createAdmissionMailbox();
  Atomics.store(mailbox.status, 0, 99);
  assertEquals(waitForAdmission(mailbox, 0), { status: "timeout" });
});

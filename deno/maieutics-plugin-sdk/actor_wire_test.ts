import { assert, assertEquals, assertThrows } from "@std/assert";
import {
  ACTOR_WIRE_MAX_FRAME_BYTES,
  ACTOR_WIRE_MAX_HEADER_BYTES,
  ActorWireFrameError,
  decodeActorWireFrame,
  encodeActorWireFrame,
} from "./actor_wire.ts";

Deno.test("Actor wire frames carry a JSON metadata header and opaque binary payload", () => {
  const header = {
    version: 1,
    type: "actor.call",
    specifier: "@acme/demo",
    actor: "ui",
    method: "bytes",
    argumentCount: 1,
  };
  const payload = new Uint8Array([0xff, 0x00, 0x80, 0x7f]);
  const encoded = encodeActorWireFrame(header, payload);
  const headerLength = new DataView(encoded.buffer, encoded.byteOffset, 4).getUint32(0, false);
  assertEquals(
    new TextDecoder().decode(encoded.subarray(4, 4 + headerLength)),
    JSON.stringify(header),
  );

  const frame = decodeActorWireFrame(encoded);
  assertEquals(frame.header, header);
  assertEquals([...frame.payload], [0xff, 0x00, 0x80, 0x7f]);
});

Deno.test("Actor wire decoding rejects invalid lengths and headers", () => {
  assertThrows(() => decodeActorWireFrame(new Uint8Array(0)), ActorWireFrameError);
  assertThrows(() => decodeActorWireFrame(new Uint8Array([0, 0, 0, 0])), ActorWireFrameError);
  assertThrows(
    () => decodeActorWireFrame(new Uint8Array([0, 0, 0, 1, 0x7b])),
    ActorWireFrameError,
  );
  assertThrows(
    () => decodeActorWireFrame(new Uint8Array([0, 0, 0, 1, 0x5b, 0x5d])),
    ActorWireFrameError,
  );
  assertThrows(
    () => decodeActorWireFrame(new Uint8Array([0, 0, 0, 1, 0xff])),
    ActorWireFrameError,
  );
  const invalidHeader = encodeActorWireFrame({});
  invalidHeader[4] = 0xff;
  assertThrows(() => decodeActorWireFrame(invalidHeader), ActorWireFrameError);
});

Deno.test("Actor wire frames enforce the shared size limit", () => {
  const header = { version: 1 };
  const overhead = encodeActorWireFrame(header).length;
  const maximumPayload = encodeActorWireFrame(
    header,
    new Uint8Array(ACTOR_WIRE_MAX_FRAME_BYTES - overhead),
  );
  assertEquals(maximumPayload.length, ACTOR_WIRE_MAX_FRAME_BYTES);
  assertEquals(
    decodeActorWireFrame(maximumPayload).payload.length,
    ACTOR_WIRE_MAX_FRAME_BYTES - overhead,
  );
  assertThrows(
    () => encodeActorWireFrame(header, new Uint8Array(ACTOR_WIRE_MAX_FRAME_BYTES - overhead + 1)),
    ActorWireFrameError,
  );
  assertThrows(
    () =>
      encodeActorWireFrame(
        { padding: "x".repeat(ACTOR_WIRE_MAX_HEADER_BYTES) },
      ),
    ActorWireFrameError,
  );
  const oversized = new Uint8Array(ACTOR_WIRE_MAX_FRAME_BYTES + 1);
  assertThrows(() => decodeActorWireFrame(oversized), ActorWireFrameError);
  assert(ACTOR_WIRE_MAX_FRAME_BYTES > ACTOR_WIRE_MAX_HEADER_BYTES);
});

import { assertEquals } from "@std/assert";
import { connectBus } from "./bus.ts";

async function withTimeout<T>(promise: Promise<T>, milliseconds: number): Promise<T> {
  let timer: ReturnType<typeof setTimeout> | undefined;
  try {
    return await Promise.race([
      promise,
      new Promise<never>((_, reject) => {
        timer = setTimeout(
          () => reject(new Error("Control bus test deadline exceeded.")),
          milliseconds,
        );
      }),
    ]);
  } finally {
    if (timer !== undefined) clearTimeout(timer);
  }
}

function startServer(
  handler: (request: Request) => Response,
  socketPath: string,
): { server: Deno.HttpServer; address: string } {
  if (Deno.build.os === "windows") {
    const server = Deno.serve({ hostname: "127.0.0.1", port: 0, onListen() {} }, handler);
    return { server, address: `127.0.0.1:${server.addr.port}` };
  }
  const server = Deno.serve({ transport: "unix", path: socketPath, onListen() {} }, handler);
  return { server, address: socketPath };
}

Deno.test("the control bus round-trips binary messages over its real IPC WebSocket", async () => {
  const directory = await Deno.makeTempDir();
  const socketPath = `${directory}/control.sock`;
  const serverReceived = Promise.withResolvers<Uint8Array>();
  const serverFailed = Promise.withResolvers<never>();
  const { server, address } = startServer((request) => {
    const { socket, response } = Deno.upgradeWebSocket(request);
    socket.binaryType = "arraybuffer";
    socket.onmessage = (event) => {
      if (typeof event.data === "string") return;
      if (!(event.data instanceof ArrayBuffer)) {
        serverFailed.reject(
          new Error("The server WebSocket received a non-ArrayBuffer binary message."),
        );
        return;
      }
      const bytes = new Uint8Array(event.data.slice());
      serverReceived.resolve(bytes);
      socket.send(bytes);
    };
    return response;
  }, socketPath);
  const clientReceived = Promise.withResolvers<Uint8Array>();
  const clientFailed = Promise.withResolvers<never>();
  let connection: Awaited<ReturnType<typeof connectBus>> | undefined;
  try {
    connection = await connectBus({
      address,
      hello: { type: "test.hello" },
      onMessage: () => {},
      onBinaryMessage: (bytes) => clientReceived.resolve(new Uint8Array(bytes)),
      onError: (error) => clientFailed.reject(error),
    });
    const payload = new Uint8Array([0, 1, 2, 127, 128, 255]);
    connection.sendBinary(payload);
    const [serverBytes, clientBytes] = await withTimeout(
      Promise.race([
        Promise.all([serverReceived.promise, clientReceived.promise]),
        clientFailed.promise,
        serverFailed.promise,
      ]),
      15_000,
    );
    assertEquals([...serverBytes], [...payload]);
    assertEquals([...clientBytes], [...payload]);
  } finally {
    connection?.close();
    await server.shutdown();
    await Deno.remove(directory, { recursive: true });
  }
});

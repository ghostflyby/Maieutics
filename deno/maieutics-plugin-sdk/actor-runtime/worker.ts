/** Worker entry point without host pool, subprocess or WebSocket transports. */
export { type LinkHandle, serveWorker } from "./worker_runtime.ts";
export { fromMessagePort, messageTransport } from "./core/transport.ts";
export { createRpcProxy } from "./core/rpc.ts";
export { createActorConnection } from "./core/connection.ts";
export { ActorTransportError } from "./core/lifetime.ts";
export { createBinaryGraphCodec } from "./core/binary_graph.ts";
export { DEFAULT_PEER_LIMITS } from "./core/peer_limits.ts";

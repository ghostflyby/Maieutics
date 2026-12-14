/**
 * Native binary graph wire codec for browser and Webview WebSocket transports.
 *
 * This is a separate entry from `browser.ts` so callers that only need JSON
 * value codecs do not pull the graph encoder into their bundle.
 */
export { BINARY_GRAPH_CODEC, createBinaryGraphCodec } from "./core/binary_graph.ts";
export type { BinaryGraphCodec, BinaryGraphOptions } from "./core/binary_graph.ts";

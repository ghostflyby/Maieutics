/** Canonical frontend-v1 text marker; file bytes have already crossed the binary object plane. */
export function attachmentMarker(sha256: string, mediaType: string, name: string): string {
  if (
    !/^[a-f0-9]{64}$/.test(sha256) ||
    !/^[a-zA-Z0-9!#$&^_.+\-]+\/[a-zA-Z0-9!#$&^_.+\-]+$/.test(mediaType)
  ) throw new Error("invalid_attachment");
  const display = name.replace(/\p{Cc}/gu, " ").replace(/\\/g, "\\\\").replace(/"/g, '\\"');
  return `[[maieutics:object sha256=${sha256} mime=${mediaType} name="${display}"]]`;
}

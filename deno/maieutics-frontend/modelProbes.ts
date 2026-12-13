export function probeRequest(sourceId: string, model?: string) {
  return {
    path: `/v1/model/sources/${encodeURIComponent(sourceId)}/probe`,
    body: { model: model?.trim() || undefined },
  };
}

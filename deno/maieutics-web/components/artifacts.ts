import { h } from "vue";
import { formatMessage } from "../localize.ts";
import { boundComponent } from "./binding.ts";
import type { ArtifactListModel, ArtifactPreviewModel } from "../contracts.ts";
export const ArtifactList = boundComponent<ArtifactListModel>(
  "ArtifactList",
  (m, t) =>
    h("section", { class: "mweb-artifacts", "aria-label": t("conversationAttachments") }, [
      h("h2", t("recentAttachments")),
      h(
        "ul",
        m.artifacts.map((item) =>
          h("li", { key: item.sha256 }, [
            h("button", {
              type: "button",
              onClick: () => m.onSelect(item),
            }, `${item.name} · ${item.size} B`),
          ])
        ),
      ),
      !m.artifacts.length ? h("p", t("noAttachmentReferences")) : null,
    ]),
);
export const ArtifactPreview = boundComponent<ArtifactPreviewModel>(
  "ArtifactPreview",
  (m, t) =>
    h("section", { class: "mweb-artifact-preview", "aria-label": t("attachmentPreview") }, [
      h("h2", m.artifact?.name ?? t("attachmentPreview")),
      m.artifact
        ? h("p", `${m.artifact.mediaType} · ${m.artifact.size} B · ${m.artifact.sha256}`)
        : null,
      m.busy ? h("p", t("reading")) : null,
      m.error ? h("p", { role: "alert" }, formatMessage(t, m.error)) : null,
      m.url && m.artifact && /^image\/(png|jpeg|webp|gif)$/.test(m.artifact.mediaType)
        ? h("img", { src: m.url, alt: m.artifact.name })
        : null,
      m.url ? h("a", { href: m.url, download: m.artifact?.name }, t("downloadAttachment")) : null,
    ]),
);

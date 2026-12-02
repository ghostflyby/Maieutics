import { h } from "vue";
import { boundComponent } from "./binding.ts";
import type { ArtifactListModel, ArtifactPreviewModel } from "../contracts.ts";
export const ArtifactList = boundComponent<ArtifactListModel>(
  "ArtifactList",
  (m) =>
    h("section", { class: "mweb-artifacts", "aria-label": "对话附件" }, [
      h("h2", "最近收到的附件（最多 128 项）"),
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
      !m.artifacts.length ? h("p", "当前未收到附件引用。") : null,
    ]),
);
export const ArtifactPreview = boundComponent<ArtifactPreviewModel>(
  "ArtifactPreview",
  (m) =>
    h("section", { class: "mweb-artifact-preview", "aria-label": "附件预览" }, [
      h("h2", m.artifact?.name ?? "附件预览"),
      m.busy ? h("p", "正在读取…") : null,
      m.error ? h("p", { role: "alert" }, m.error) : null,
      m.url && m.artifact && /^image\/(png|jpeg|webp|gif)$/.test(m.artifact.mediaType)
        ? h("img", { src: m.url, alt: m.artifact.name })
        : null,
      m.url ? h("a", { href: m.url, download: m.artifact?.name }, "下载附件") : null,
    ]),
);

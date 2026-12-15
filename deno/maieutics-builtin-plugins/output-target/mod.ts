import { defineExtensionPoint, type SystemPrompt } from "@maieutics/plugin-sdk";

export const instructions: SystemPrompt = defineExtensionPoint(
  "SystemPrompt",
  ({ outputTarget }) => {
    if (outputTarget === null) return [];
    const { kind, media } = outputTarget;
    const target = kind === "human"
      ? "human"
      : kind === "parentAgent"
      ? "parent agent model"
      : "unattended consumer";
    const content = "Output target capabilities for this run:\n" +
      `Target: ${target}.\n` +
      "Text: supported.\n" +
      `Structured data: ${media.structured ? "supported" : "not supported"}.\n` +
      `Images: ${media.image ? "supported" : "not supported"}.\n` +
      `Documents: ${media.document ? "supported" : "not supported"}.\n` +
      "These are the output target's capabilities, independent of your own input capability. " +
      (media.image
        ? "You may use image artifacts when useful. Include their resource references and explain relevant findings in text. "
        : "Convey relevant visual information in text; the target cannot read image content. Keep resource references for retrieval. ") +
      (media.document
        ? "You may use document artifacts when useful. Include their resource references and explain relevant findings in text. "
        : "Convey relevant document information in text; the target cannot read document content. Keep resource references for retrieval. ") +
      "Keep binary image or document data out of prose and JSON. Follow the output authoring instructions for presentation syntax.";
    return [{ name: "output-target", content }];
  },
);

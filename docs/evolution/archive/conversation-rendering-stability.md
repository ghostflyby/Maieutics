# Stable streaming output and scroll position

## Scope

Reduce visible flashes and scroll jumps in the shared Web and VS Code conversation
renderer. Keep the existing rendering protocol, isolation boundaries and output formats.
Treat stylesheet replacement, renderer transitions and table reflow as separate
hypotheses. The presence of a table alone does not establish the cause.

## Rendering contract

- In `deno/maieutics-output-client/renderer.js`, keep the theme stylesheet attached for
  the lifetime of a render root when its URL is unchanged. Preserve cascade order and
  allow intentional theme updates. Replacing rendered children must not discard the
  persistent stylesheet. Cover the Markdown path in `mod.ts` as well.
- Keep valid content visible while a newer revision is prepared. Reuse compatible Vue
  mounts and stable Markdown regions. Commit a replacement only after checking output
  identity, revision and cancellation. Retain fallback behavior on failure and dispose
  superseded mounts, listeners and styles exactly once.
- Preserve completed content while the trailing Markdown block is ambiguous. A table
  delimiter can reinterpret a preceding paragraph. Allow necessary reflow and preserve
  horizontal scrolling, selection and code-tab state where content is unchanged.
  Avoid imposing fixed column widths on every table.
- In `deno/maieutics-ui/vue/ConversationHistorySurface.vue`, coordinate size measurement
  and scroll correction. Follow the bottom only while following is enabled. Otherwise
  anchor the visible message and its viewport offset as earlier rows change height.

## Diagnosis and acceptance

Compare the same stream in both hosts. Observe render-root and stylesheet identity,
fallback and enhanced-render commits, row height and scroll offset at frame boundaries.
Use render completion and resize signals. Keep diagnostics free of message text.

| Scenario                                         | Required behavior                                                                 |
| ------------------------------------------------ | --------------------------------------------------------------------------------- |
| Plain paragraphs, warm and cold theme            | No blank or unstyled intermediate frame after content appears                     |
| Delayed enhanced output and stale replies        | Existing content stays visible and older revisions cannot overwrite newer content |
| Header, delimiter and progressively longer cells | Table remains readable without repeated jumps or horizontal reset                 |
| Reader scrolled into history                     | The visible anchor stays in place as the tail grows                               |
| Following the latest output                      | The final line remains visible without oscillating scroll corrections             |
| Completion, cancellation and remount             | No duplicate content, styles or interactive handlers                              |

Include a non-table comparison before changing table-specific CSS. A remaining layout
change caused by new content is acceptable when the reader's position stays stable.

import messages from "./locales/en.json" with { type: "json" };
import { formatOutputMessage } from "./localization.ts";
import { mountVueIsland } from "./vueIslands.ts";
import { arrangeRootChildren, reconcileChildren, syncOutputStylesheet } from "./renderDom.ts";

"use strict";

const STYLE = `
.maieutics-turn { font-family: var(--vscode-font-family, system-ui, sans-serif); font-size: var(--vscode-font-size, 13px); color: var(--vscode-foreground, CanvasText); }
.maieutics-turn ul.tools { list-style: none; margin: 0 0 8px; padding: 0; }
.maieutics-turn ul.tools li { padding: 1px 0; }
.maieutics-turn ul.tools > .ok::before { content: "✅ "; }
.maieutics-turn ul.tools > .error::before { content: "❌ "; }
.maieutics-turn ul.tools > .running::before { content: "⏳ "; }
.maieutics-turn ol.timeline { list-style: none; margin: 0 0 8px 5px; padding: 0 0 0 16px; border-left: 2px solid var(--vscode-panel-border, #8885); }
.maieutics-turn .timeline-entry { position: relative; margin: 0 0 12px; }
.maieutics-turn .timeline-entry::before { content: ""; position: absolute; left: -21px; top: 8px; width: 8px; height: 8px; border-radius: 50%; background: var(--vscode-descriptionForeground); }
.maieutics-turn .markdown-unavailable { white-space: pre-wrap; }
.maieutics-turn details.timeline-node { margin: 0; padding: 0; min-width: 0; }
.maieutics-turn details.timeline-node > summary { cursor: pointer; display: grid; grid-template-columns: 14px 14px max-content minmax(0, 1fr); align-items: center; column-gap: 8px; min-height: 28px; padding: 2px 4px; border-radius: 4px; list-style: none; line-height: 1.5; }
.maieutics-turn details.timeline-node > summary:hover { background: var(--vscode-list-hoverBackground, rgba(128, 128, 128, 0.08)); }
.maieutics-turn details.timeline-node > summary:focus-visible { outline: 1px solid var(--vscode-focusBorder); outline-offset: -1px; }
.maieutics-turn details.timeline-node > summary::-webkit-details-marker { display: none; }
.maieutics-turn .disclosure { display: flex; align-items: center; justify-content: center; color: var(--vscode-descriptionForeground); }
.maieutics-turn .disclosure svg { width: 14px; height: 14px; }
.maieutics-turn details.timeline-node[open] > summary .disclosure { transform: rotate(90deg); }
.maieutics-turn .status-icon { font-size: 13px; line-height: 1; text-align: center; color: var(--vscode-descriptionForeground); }
.maieutics-turn .status-icon.ok { color: var(--vscode-testing-iconPassed, #388a34); }
.maieutics-turn .status-icon.error { color: var(--vscode-testing-iconFailed, #c74e39); }
.maieutics-turn .status-icon.warning { color: var(--vscode-editorWarning-foreground, #9a6700); }
.maieutics-turn .node-title { font-weight: 500; max-width: min(40vw, 320px); overflow: hidden; white-space: nowrap; text-overflow: ellipsis; }
.maieutics-turn .preview { min-width: 0; color: var(--vscode-descriptionForeground); font-family: var(--vscode-editor-font-family, monospace); font-size: 0.9em; opacity: 0.8; white-space: nowrap; overflow: hidden; text-overflow: ellipsis; }
.maieutics-turn details.timeline-node[open] > summary > .preview { display: none; }
.maieutics-turn .node-body { margin: 6px 0 8px 11px; padding-left: 17px; border-left: 1px solid var(--vscode-panel-border, rgba(128, 128, 128, 0.25)); line-height: 1.5; }
.maieutics-turn pre.json, .maieutics-turn pre.original { white-space: pre-wrap; overflow-wrap: anywhere; }
.maieutics-turn .detail-label { opacity: 0.75; margin-top: 8px; }
.maieutics-turn .text { margin-top: 4px; line-height: 1.5; }
.maieutics-turn .note { opacity: 0.8; margin-top: 8px; }
.maieutics-turn .detail { opacity: 0.75; }
.maieutics-turn .meta { opacity: 0.8; margin-top: 8px; }
.maieutics-turn .md { line-height: 1.5; }
.maieutics-turn .md h1, .maieutics-turn .md h2, .maieutics-turn .md h3,
.maieutics-turn .md h4, .maieutics-turn .md h5, .maieutics-turn .md h6 { margin: 10px 0 4px; }
.maieutics-turn .md p { margin: 4px 0; }
.maieutics-turn .md ul, .maieutics-turn .md ol { margin: 4px 0; padding-left: 22px; }
.maieutics-turn .md code {
  font-family: var(--vscode-editor-font-family, monospace);
  font-size: var(--vscode-editor-font-size, 12px);
  background: var(--vscode-textCodeBlock-background);
}
.maieutics-turn .md a { color: var(--vscode-textLink-foreground); }
.maieutics-turn pre.code, .maieutics-turn pre.diff {
  font-family: var(--vscode-editor-font-family, monospace);
  font-size: var(--vscode-editor-font-size, 12px);
  background: var(--vscode-textCodeBlock-background);
  padding: 6px 8px; margin: 4px 0 8px; overflow-x: auto;
}
.maieutics-turn .diffline { white-space: pre; }
.maieutics-turn .add { color: var(--vscode-gitDecoration.addedResourceForeground, #81b88b); }
.maieutics-turn .del { color: var(--vscode-gitDecoration.deletedResourceForeground, #c74e39); }
.maieutics-turn .hunk { opacity: 0.7; }
.maieutics-turn .reasoning { margin: 6px 0; color: var(--vscode-descriptionForeground); }
.maieutics-turn .continuations { margin: 6px 0; color: var(--vscode-descriptionForeground); }
.maieutics-turn .reasoning summary { cursor: pointer; }
.maieutics-turn .reasoning pre { white-space: pre-wrap; overflow-wrap: anywhere; font: inherit; }
.maieutics-turn .subagents { margin: 6px 0; }
.maieutics-turn .subagent {
  margin: 4px 0 10px; padding: 2px 0 2px 10px;
  border-left: 2px solid var(--vscode-panel-border, rgba(128, 128, 128, 0.35));
}
.maieutics-turn .subagent-head { opacity: 0.85; margin-bottom: 2px; }
.maieutics-turn .presentation { margin: 4px 0; }
.maieutics-turn .presentation-heading { display: flex; align-items: center; gap: 6px; margin-bottom: 4px; }
.maieutics-turn .presentation-badge { font-size: 0.8em; padding: 1px 6px; border-radius: 8px; background: var(--vscode-badge-background, #8883); }
.maieutics-turn .presentation-badge.tone-success { background: var(--vscode-testing-iconPassed, #388a34); color: #fff; }
.maieutics-turn .presentation-badge.tone-warning { background: var(--vscode-editorWarning-foreground, #9a6700); color: #fff; }
.maieutics-turn .presentation-badge.tone-error { background: var(--vscode-errorForeground, #c74e39); color: #fff; }
.maieutics-turn .presentation-badge.tone-info { background: var(--vscode-textLink-foreground, #1a85ff); color: #fff; }
.maieutics-turn .presentation-summary { font-weight: 500; }
.maieutics-turn .presentation table { border-collapse: collapse; margin: 4px 0; }
.maieutics-turn .presentation th, .maieutics-turn .presentation td { border: 1px solid var(--vscode-panel-border, #8885); padding: 2px 6px; text-align: left; }
.maieutics-turn .presentation-key-value { display: grid; grid-template-columns: max-content 1fr; gap: 2px 8px; margin: 4px 0; }
.maieutics-turn .presentation-key-value dt { opacity: 0.8; }
.maieutics-turn .presentation-key-value dd { margin: 0; }
.maieutics-turn .presentation-component { margin-top: 4px; }
.maieutics-turn .tool-raw { margin-top: 4px; }
.maieutics-turn .tool-raw > summary { cursor: pointer; opacity: 0.8; }
`;

function escapeHtml(value) {
  return String(value)
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
}

function formatTokens(value) {
  if (typeof value !== "number") return "";
  if (value < 1000) return String(value);
  if (value < 1000000) return `${(value / 1000).toFixed(1)}k`;
  return `${(value / 1000000).toFixed(1)}M`;
}

/** Sub-cent estimates need more precision than a two-decimal currency format. */
function formatCost(value) {
  if (typeof value !== "number" || value < 0) return "";
  if (value === 0) return "0";
  if (value >= 0.01) return value.toFixed(2);
  return value.toFixed(6).replace(/0+$/, "").replace(/\.$/, "");
}

/** Compact token, cache, and cost metadata shared by turn headers and receipts. */
function usageMeta(usage, t) {
  if (!usage || typeof usage !== "object") return [];
  const parts = [];
  const input = formatTokens(usage.inputTokens);
  const output = formatTokens(usage.outputTokens);
  if (input !== "" || output !== "") parts.push(t(messages.tokens, input, output));
  if (typeof usage.cachedInputTokens === "number") {
    parts.push(t(messages.cachedTokens, formatTokens(usage.cachedInputTokens)));
  }
  if (typeof usage.estimatedCostUsd === "number") {
    parts.push(t(messages.estimatedCost, formatCost(usage.estimatedCostUsd)));
  }
  return parts;
}

function formatDuration(ms) {
  if (typeof ms !== "number") return "";
  if (ms < 1000) return `${ms}ms`;
  const seconds = ms / 1000;
  if (seconds < 60) return `${seconds.toFixed(1)}s`;
  const minutes = Math.floor(seconds / 60);
  return `${minutes}m ${Math.round(seconds - minutes * 60)}s`;
}

// ---- edit diffs (same fence shape as turnView.ts fencedDiffLines) ----

/** Diff body lines rendered per tool; the server already bounds the text,
 * this only caps the visible preview. */
const MaximumDiffPreviewLines = 40;

function diffBodyLines(diff, t) {
  const unified = typeof diff.unified === "string" ? diff.unified : "";
  const body = unified.length > 0 && unified.endsWith("\n")
    ? unified.slice(0, -1).split("\n")
    : unified.split("\n");
  const lines = body.slice(0, MaximumDiffPreviewLines);
  if (body.length > MaximumDiffPreviewLines || diff.truncated === true) {
    lines.push(t(messages.diffTruncated));
  }
  return lines;
}

function diffLineClass(line) {
  if (line.startsWith("+++") || line.startsWith("---") || line.startsWith("@@")) return "hunk";
  if (line.startsWith("+")) return "add";
  if (line.startsWith("-")) return "del";
  return "";
}

/** A snapshot diff as a colorized <pre>; the unified text is raw here and is
 * escaped line by line. */
function diffHtml(diff, t) {
  const rows = diffBodyLines(diff, t)
    .map((line) => `<div class="diffline ${diffLineClass(line)}">${escapeHtml(line)}</div>`)
    .join("");
  return `<pre class="diff">${rows}</pre>`;
}

/** Safe fallback for hosts without a Markdown renderer (never a partial parser). */
function plainMarkdown(text) {
  return `<pre class="markdown-unavailable">${escapeHtml(text)}</pre>`;
}

function toolPresentationRecord(tool) {
  const value = tool && typeof tool.presentation === "object" && tool.presentation !== null &&
      !Array.isArray(tool.presentation)
    ? tool.presentation
    : null;
  return value;
}

function presentationBlockHtml(block, t, markdownToHtml) {
  if (!block || typeof block !== "object") return "";
  switch (block.kind) {
    case "markdown":
      return typeof block.text === "string"
        ? `<div class="presentation-markdown">${markdownToHtml(block.text)}</div>`
        : "";
    case "keyValue":
      return Array.isArray(block.items)
        ? `<dl class="presentation-key-value">${
          block.items.slice(0, 256).map((item) =>
            item && typeof item === "object"
              ? `<dt>${escapeHtml(String(item.key ?? ""))}</dt><dd>${
                escapeHtml(String(item.value ?? ""))
              }</dd>`
              : ""
          ).join("")
        }</dl>`
        : "";
    case "table": {
      if (!Array.isArray(block.columns) || !Array.isArray(block.rows)) return "";
      const columns = block.columns.slice(0, 64).map((column) =>
        `<th>${escapeHtml(String(column ?? ""))}</th>`
      ).join("");
      const rows = block.rows.slice(0, 1000).map((row) =>
        `<tr>${
          (Array.isArray(row) ? row : []).slice(0, 64).map((cell) =>
            `<td>${escapeHtml(String(cell ?? ""))}</td>`
          ).join("")
        }</tr>`
      ).join("");
      return `<div class="presentation-table"><table><thead><tr>${columns}</tr></thead><tbody>${rows}</tbody></table>${
        block.truncated === true
          ? `<div class="note">${escapeHtml(t(messages.toolTruncated))}</div>`
          : ""
      }</div>`;
    }
    case "diff":
      if (typeof block.unified !== "string") return "";
      return `<div class="presentation-diff"><div class="detail-label">${
        escapeHtml(String(block.path ?? ""))
      }</div>${diffHtml({ unified: block.unified, truncated: block.truncated === true }, t)}</div>`;
    case "code":
      if (typeof block.code !== "string") return "";
      return `<pre class="code presentation-code"><code${
        typeof block.language === "string" && block.language.length > 0
          ? ` class="language-${escapeHtml(block.language.slice(0, 64))}"`
          : ""
      }>${escapeHtml(block.code)}</code></pre>${
        block.truncated === true
          ? `<div class="note">${escapeHtml(t(messages.toolTruncated))}</div>`
          : ""
      }`;
    default:
      return "";
  }
}

function presentationHtml(tool, t, markdownToHtml) {
  const presentation = toolPresentationRecord(tool);
  if (!presentation) return "";
  const parts = [];
  const summary = typeof presentation.summary === "string"
    ? presentation.summary.slice(0, 200)
    : "";
  const badge = presentation.badge && typeof presentation.badge === "object" &&
      typeof presentation.badge.label === "string"
    ? presentation.badge
    : null;
  if (summary || badge) {
    parts.push(
      `<div class="presentation-heading">${
        badge
          ? `<span class="presentation-badge tone-${
            escapeHtml(String(badge.tone ?? "neutral").replace(/[^a-z]/g, ""))
          }">${escapeHtml(badge.label.slice(0, 64))}</span>`
          : ""
      }${summary ? `<span class="presentation-summary">${escapeHtml(summary)}</span>` : ""}</div>`,
    );
  }
  if (Array.isArray(presentation.blocks)) {
    parts.push(
      presentation.blocks.slice(0, 32).map((block) =>
        presentationBlockHtml(block, t, markdownToHtml)
      ).join(""),
    );
  }
  const display = presentation.displayBundle && typeof presentation.displayBundle === "object"
    ? presentation.displayBundle
    : presentation.display && typeof presentation.display === "object"
    ? presentation.display
    : null;
  if (display) {
    if (typeof display["text/markdown"] === "string") {
      parts.push(
        `<div class="presentation-display">${markdownToHtml(display["text/markdown"])}</div>`,
      );
    } else if (typeof display["text/plain"] === "string") {
      parts.push(`<pre class="presentation-display">${escapeHtml(display["text/plain"])}</pre>`);
    } else {
      parts.push(
        `<pre class="json presentation-display">${
          escapeHtml(JSON.stringify(display, null, 2))
        }</pre>`,
      );
    }
  }
  if (
    presentation.component && typeof presentation.component === "object" &&
    typeof presentation.component.presenter === "string"
  ) {
    const component = presentation.component;
    parts.push(
      `<div class="presentation-component" data-presenter="${
        escapeHtml(component.presenter.slice(0, 64))
      }" data-plugin-id="${
        escapeHtml(String(presentation.pluginId ?? "").slice(0, 128))
      }" data-comm-id="${
        escapeHtml(String(component.commId ?? "").slice(0, 128))
      }" data-readonly="${tool.readOnly === true ? "true" : "false"}">${
        tool.readOnly === true
          ? `<div class="note presentation-readonly">${escapeHtml(t(messages.collapsed))}</div>`
          : `<div class="note presentation-interactive">${escapeHtml(t(messages.expand))}</div>`
      }</div>`,
    );
  }
  return `<div class="presentation">${parts.join("")}</div>`;
}

/** One tool row of a timeline (parent or subagent): status mark, name,
 * argument/duration detail, and the colorized diff body. All fields are
 * escaped — tool arguments are untrusted model output. */
function toolLi(tool, t, markdownToHtml = plainMarkdown) {
  const diff = tool && typeof tool.diff === "object" && tool.diff !== null ? tool.diff : null;
  const detail = [
    typeof tool.argsSummary === "string" && tool.argsSummary.length > 0
      ? `<span class="detail"><code>${escapeHtml(tool.argsSummary)}</code></span>`
      : "",
    diff !== null
      ? `<span class="detail"><code>+${escapeHtml(String(diff.additions))} −${
        escapeHtml(String(diff.deletions))
      }</code></span>`
      : "",
    typeof tool.durationMs === "number"
      ? `<span class="detail">${escapeHtml(formatDuration(tool.durationMs))}</span>`
      : "",
  ].filter((part) => part !== "").join(" · ");
  const raw = [
    tool.arguments !== undefined
      ? `<div class="detail-label">${escapeHtml(t(messages.arguments))}</div><pre class="json">${
        escapeHtml(JSON.stringify(tool.arguments, null, 2))
      }</pre>`
      : "",
    tool.progress
      ? `<div class="detail-label">${escapeHtml(t(messages.progress))}</div><pre class="original">${
        escapeHtml(tool.progress)
      }</pre>`
      : "",
    tool.result !== undefined
      ? `<div class="detail-label">${escapeHtml(t(messages.result))}</div><pre class="json">${
        escapeHtml(JSON.stringify(tool.result, null, 2))
      }</pre>`
      : "",
    typeof tool.note === "string" && tool.note.length > 0
      ? `<div class="detail-label">${escapeHtml(t(messages.toolNote))}</div><div class="note">${
        escapeHtml(tool.note)
      }</div>`
      : "",
  ].join("");
  const presentation = presentationHtml(tool, t, markdownToHtml);
  const rawDetails = raw === ""
    ? ""
    : `<details class="tool-raw"><summary>${escapeHtml(t(messages.arguments))} / ${
      escapeHtml(t(messages.result))
    }</summary>${raw}</details>`;
  return `<li class="${escapeHtml(tool.status)}">${escapeHtml(tool.tool)}${
    detail === "" ? "" : ` · ${detail}`
  }${presentation}${diff !== null ? diffHtml(diff, t) : ""}${rawDetails}${
    tool.detailsTruncated ? `<div class="note">${escapeHtml(t(messages.toolTruncated))}</div>` : ""
  }</li>`;
}

/** Summary text is always escaped plain text; it cannot inject HTML or command links. */
function reasoningHtml(summaries, t) {
  if (!Array.isArray(summaries)) return "";
  const entries = summaries.filter((entry) =>
    entry !== null && typeof entry === "object" && typeof entry.text === "string" &&
    entry.text.length > 0
  );
  const note = entries.reduce((count, entry) => count + entry.text.length, 0) >= 20_000
    ? `<div class="note">${escapeHtml(t(messages.reasoningTruncated))}</div>`
    : "";
  return entries.map((entry) => `<pre class="original">${escapeHtml(entry.text)}</pre>`).join(
    "\n",
  ) + note;
}

function toolListHtml(tools, t, markdownToHtml = plainMarkdown) {
  return `<ul class="tools">${tools.map((tool) => toolLi(tool, t, markdownToHtml)).join("")}</ul>`;
}

function continuationsHtml(continuations, t) {
  if (!Array.isArray(continuations) || continuations.length === 0) return "";
  const rows = continuations.slice(0, 32).map((entry) => {
    if (!entry || typeof entry !== "object") return "";
    const attempt = typeof entry.attempt === "number" ? Math.max(1, Math.trunc(entry.attempt)) : 1;
    const maximum = typeof entry.maxContinuations === "number"
      ? Math.max(attempt, Math.trunc(entry.maxContinuations))
      : attempt;
    const feedback = typeof entry.feedback === "string" ? entry.feedback : "";
    const reason = typeof entry.reason === "string" ? entry.reason : "";
    const detail = [feedback, reason ? `(${reason})` : ""].filter((part) => part.length > 0).join(
      " ",
    );
    const title = `${t(messages.continuation)} ${attempt}/${maximum}`;
    return `<div class="note">🔁 ${escapeHtml(title)}${
      detail ? `: ${escapeHtml(detail)}` : ""
    }</div>`;
  }).filter((row) => row.length > 0);
  return rows.length === 0 ? "" : `<div class="continuations">${rows.join("")}</div>`;
}

/** Status marks of the subagent timeline (⏳ running, ✅ ok, ❌ failed,
 * 🚫 cancelled — the cancelled child publishes run.failed code=cancelled). */
const SubagentMarks = { running: "⏳", ok: "✅", failed: "❌", cancelled: "🚫" };

function subagentMark(child) {
  return SubagentMarks[child.status] ?? SubagentMarks.running;
}

/** The folded subagent child runs as indented sections inside the timeline:
 * a status heading, the child's tool rows, then its report text (rendered
 * through the same escape-first markdown pass as the answer). */
function subagentsHtml(
  subagents,
  overflow = false,
  markdownToHtml = plainMarkdown,
  t = formatOutputMessage,
) {
  const many = subagents.length > 1;
  const sections = subagents.map((child, index) => {
    const body = [reasoningHtml(child.reasoning, t)];
    if (Array.isArray(child.tools) && child.tools.length > 0) {
      body.push(toolListHtml(child.tools, t, markdownToHtml));
    }
    if (typeof child.text === "string" && child.text.length > 0) {
      body.push(`<div class="text">${markdownToHtml(child.text)}</div>`);
    }
    if (child.truncated) {
      body.push(`<div class="note">⚠️ ${escapeHtml(t(messages.childTruncated))}</div>`);
    }
    if (overflow) {
      body.push(`<div class="note">⚠️ ${escapeHtml(t(messages.childrenOverflow))}</div>`);
    }
    const head = `🤖 ${many ? t(messages.childHeading, index + 1) : t(messages.child)} · ${
      subagentMark(child)
    }`;
    return `<div class="subagent"><div class="subagent-head">${escapeHtml(head)}</div>${
      body.join("\n")
    }</div>`;
  });
  return `<div class="subagents">${sections.join("\n")}</div>`;
}

/** The structured timeline (the default view): tool rows with diffs, the
 * subagent child timeline, the answer, truncation/error notes, and the
 * terminal model/token metadata. */
function renderExpanded(turn, markdownToHtml = plainMarkdown, t = formatOutputMessage) {
  const parts = [];
  if (Array.isArray(turn.timeline) && turn.timeline.length > 0) {
    parts.push(timelineHtml(turn, markdownToHtml, t));
  } else {
    const reasoning = reasoningHtml(turn.reasoning, t);
    if (reasoning) parts.push(reasoning);
    if (Array.isArray(turn.tools) && turn.tools.length > 0) {
      parts.push(toolListHtml(turn.tools, t, markdownToHtml));
    }
    if (Array.isArray(turn.subagents) && turn.subagents.length > 0) {
      parts.push(subagentsHtml(turn.subagents, turn.subagentsOverflow === true, markdownToHtml, t));
    }
  }
  const continuations = continuationsHtml(turn.continuations, t);
  if (continuations) parts.push(continuations);
  if (
    !turn.error && typeof turn.text === "string" && turn.text.length > 0 &&
    !(Array.isArray(turn.timeline) &&
      turn.timeline.some((entry) => entry?.kind === "text" && entry.text === turn.text))
  ) {
    parts.push(`<div class="text">${markdownToHtml(turn.text)}</div>`);
  }
  if (turn.truncated) {
    parts.push(
      `<div class="note">⚠️ ${escapeHtml(t(messages.outputTruncated))}</div>`,
    );
  }
  if (turn.error) {
    parts.push(
      `<div class="note">❌ <code>${escapeHtml(turn.error.code)}</code> — ${
        escapeHtml(turn.error.message)
      }</div>`,
    );
  }
  // Terminal metadata: which model answered and what it cost in tokens.
  const meta = [];
  if (turn.model && typeof turn.model === "object") {
    meta.push(`<code>${escapeHtml(turn.model.provider)}/${escapeHtml(turn.model.model)}</code>`);
  }
  if (turn.usage && typeof turn.usage === "object") {
    for (const part of usageMeta(turn.usage, t)) meta.push(escapeHtml(part));
  }
  if (meta.length > 0) parts.push(`<div class="meta">${meta.join(" \u00b7 ")}</div>`);
  return parts.length > 0 ? parts.join("\n") : `<em>${escapeHtml(t(messages.empty))}</em>`;
}

/** Ordered display entries reference the folded summaries, tools and children, so
 * status updates replace one row without losing the earlier model rounds. */
function timelineHtml(turn, markdownToHtml, t) {
  const rows = [];
  for (const entry of turn.timeline) {
    if (entry === null || typeof entry !== "object") continue;
    let body = "";
    if (entry.kind === "text" && typeof entry.text === "string" && entry.text) {
      body = `<div class="text">${markdownToHtml(entry.text)}</div>`;
    } else if (entry.kind === "reasoning") {
      body = reasoningHtml(
        (Array.isArray(turn.reasoning) ? turn.reasoning : []).filter((summary) =>
          summary?.messageId === entry.messageId
        ),
        t,
      );
    } else if (entry.kind === "tool" && turn.tools?.[entry.index]) {
      body = toolListHtml([turn.tools[entry.index]], t, markdownToHtml);
    } else if (entry.kind === "subagent" && turn.subagents?.[entry.index]) {
      body = subagentsHtml([turn.subagents[entry.index]], false, markdownToHtml, t);
    }
    if (body) rows.push(body);
  }
  if (turn.timelineTruncated) {
    rows.push(`<li class="note">⚠️ ${escapeHtml(t(messages.timelineTruncated))}</li>`);
  }
  if (turn.subagentsOverflow) {
    rows.push(`<li class="note">⚠️ ${escapeHtml(t(messages.childrenOverflow))}</li>`);
  }
  return rows.join("\n");
}

function compact(value) {
  const text = String(value ?? "").replace(/\s+/g, " ").trim();
  return text.length > 110 ? `${text.slice(0, 110)}…` : text;
}

function collapsedNode(id, title, preview, body, kind = "text", t = formatOutputMessage) {
  const icons = {
    "✅": ["✓", "ok", t(messages.ok)],
    "❌": ["×", "error", t(messages.failed)],
    "⏳": ["◌", "running", t(messages.running)],
    "🚫": ["−", "cancelled", t(messages.cancelled)],
    "⚠️": ["!", "warning", t(messages.warning)],
    "🤖": ["◇", "agent", t(messages.child)],
  };
  const mark = Object.keys(icons).find((mark) => title.startsWith(mark));
  const [glyph, status, label] = mark
    ? icons[mark]
    : ["·", "neutral", kind === "reasoning" ? t(messages.reasoning) : t(messages.activity)];
  const name = mark ? title.slice(mark.length).trim() : title;
  return `<details class="timeline-node ${escapeHtml(kind)}" data-node-id="${
    escapeHtml(id)
  }"><summary><span class="disclosure" aria-hidden="true"><svg viewBox="0 0 16 16" fill="none"><path d="M6 4l4 4-4 4" stroke="currentColor" stroke-width="1.5" stroke-linecap="round" stroke-linejoin="round"/></svg></span><span class="status-icon ${status}" role="img" aria-label="${
    escapeHtml(label)
  }">${glyph}</span><span class="node-title">${escapeHtml(name)}</span><span class="preview">${
    escapeHtml(compact(preview))
  }</span></summary><div class="node-body">${body}</div></details>`;
}

/** Show the target itself instead of JSON punctuation in the collapsed tool row. */
function toolPreview(tool) {
  const args = tool.arguments;
  if (args && typeof args === "object" && !Array.isArray(args)) {
    for (const key of ["uri", "path", "command", "query", "pattern"]) {
      if (typeof args[key] === "string" && args[key]) return args[key];
    }
  }
  return tool.argsSummary;
}

/** The sole Agent rendering: compact nodes which reveal their original content on demand. */
function render(turn, markdownToHtml = plainMarkdown, t = formatOutputMessage) {
  const parts = [];
  if (
    turn.nodeId === "header" ||
    (!turn.nodeId && (turn.runId || turn.error || turn.model || turn.usage || turn.truncated))
  ) {
    const title = turn.streaming
      ? `⏳ ${t(messages.running)}`
      : turn.error?.code === "run_cancelled"
      ? `🚫 ${t(messages.cancelled)}`
      : turn.error
      ? `❌ ${t(messages.failed)}`
      : turn.truncated
      ? `⚠️ ${t(messages.truncated)}`
      : `✅ ${t(messages.completed)}`;
    const meta = [];
    if (turn.model) meta.push(`${turn.model.provider}/${turn.model.model}`);
    if (turn.usage) meta.push(...usageMeta(turn.usage, t));
    if (turn.timelineTruncated) meta.push(`⚠️ ${t(messages.timelineTruncated)}`);
    if (turn.subagentsOverflow) meta.push(`⚠️ ${t(messages.childrenOverflow)}`);
    const body = (turn.input
      ? `<div class="detail-label">${escapeHtml(t(messages.input))}</div><pre class="original">${
        escapeHtml(turn.input)
      }</pre>`
      : "") +
      renderExpanded(
        {
          ...turn,
          text: turn.error ? turn.text : "",
          timeline: [],
          tools: [],
          reasoning: [],
          subagents: [],
          continuations: [],
        },
        markdownToHtml,
        t,
      );
    parts.push(
      collapsedNode("header", title, turn.error?.message ?? meta.join(" · "), body, "status", t),
    );
    if (turn.nodeId === "header") {
      const headerContinuations = continuationsHtml(turn.continuations, t);
      if (headerContinuations) {
        parts.push(headerContinuations);
      }
      return parts.join("\n");
    }
  }
  const entries = Array.isArray(turn.timeline) ? turn.timeline : [
    ...(Array.isArray(turn.reasoning) ? turn.reasoning : []).map((entry) => ({
      kind: "reasoning",
      messageId: entry.messageId,
    })),
    ...(Array.isArray(turn.tools) ? turn.tools : []).map((_, index) => ({ kind: "tool", index })),
    ...(Array.isArray(turn.subagents) ? turn.subagents : []).map((_, index) => ({
      kind: "subagent",
      index,
    })),
  ];
  for (const [index, entry] of entries.entries()) {
    if (!entry || typeof entry !== "object") continue;
    let title = "", preview = "";
    if (entry.kind === "text" && typeof entry.text === "string" && entry.text) {
      title = t(messages.assistant);
      preview = entry.text;
    } else if (entry.kind === "reasoning" && Array.isArray(turn.reasoning)) {
      const summary = turn.reasoning.find((item) => item?.messageId === entry.messageId);
      if (summary?.text) {
        title = t(messages.reasoning);
        preview = summary.text;
      }
    } else if (entry.kind === "tool" && turn.tools?.[entry.index]) {
      const tool = turn.tools[entry.index];
      const presentation = toolPresentationRecord(tool);
      const summary = typeof presentation?.summary === "string" && presentation.summary.length > 0
        ? presentation.summary
        : tool.tool;
      const badge = presentation?.badge && typeof presentation.badge.label === "string"
        ? ` · ${presentation.badge.label}`
        : "";
      title = `${
        tool.status === "running" ? "⏳" : tool.status === "error" ? "❌" : "✅"
      } ${summary}${badge}`;
      preview = [
        toolPreview(tool),
        typeof tool.durationMs === "number" ? formatDuration(tool.durationMs) : "",
      ].filter(Boolean).join(" · ");
    } else if (entry.kind === "subagent" && turn.subagents?.[entry.index]) {
      const child = turn.subagents[entry.index];
      title = `🤖 ${t(messages.child)} · ${subagentMark(child)}`;
      preview = child.text ?? "";
    }
    if (title) {
      if (entry.kind === "text") {
        parts.push(`<div class="assistant-reply">${markdownToHtml(entry.text)}</div>`);
        continue;
      }
      parts.push(
        collapsedNode(
          turn.nodeId ?? `entry:${index}`,
          title,
          preview,
          renderExpanded(
            {
              timeline: [entry],
              tools: turn.tools,
              reasoning: turn.reasoning,
              subagents: turn.subagents,
            },
            markdownToHtml,
            t,
          ),
          entry.kind,
          t,
        ),
      );
    }
  }
  const continuations = continuationsHtml(turn.continuations, t);
  if (continuations) parts.push(continuations);
  if (
    !turn.error && typeof turn.text === "string" && turn.text &&
    !entries.some((entry) => entry?.kind === "text" && entry.text === turn.text)
  ) {
    parts.push(`<div class="assistant-reply">${markdownToHtml(turn.text)}</div>`);
  }
  return parts.join("\n") || `<em>${escapeHtml(t(messages.empty))}</em>`;
}

/** Browser-only renderer; its owner supplies transport and native Markdown adaptation. */
export function createRenderer(
  {
    sendMessage,
    renderMarkdown,
    stylesheetUrl,
    offline = false,
    mountVue =
      /** @type {NonNullable<import("./types.d.ts").OutputRendererOptions["mountVueIsland"]>} */ (
        (element, code, progressive) => mountVueIsland(element, code, progressive)
      ),
    localize = formatOutputMessage,
    onCommit = /** @type {(outputId: string) => void} */ (() => {}),
  },
) {
  const t = localize;
  const states = new Map();
  const pending = new Map();
  const streams = new Map();
  const diagnostics = new WeakMap();
  const copies = new Map();
  const releaseRegion = (region) => {
    region?.interactions?.abort();
    region?.dispose?.();
  };
  const releaseState = (state) => {
    state.lifetime.abort();
    state.interactions?.abort();
    for (const region of state.regions.values()) releaseRegion(region);
    state.regions.clear();
    for (const documentId of state.documents) {
      streams.delete(documentId);
      sendMessage({ source: "maieutics-output", type: "cancel", documentId });
    }
  };
  const current = (outputId, state, revision, signal) =>
    states.get(outputId) === state && state.revision === revision && !signal?.aborted;
  const rememberCodeTabs = (element, state) => {
    for (const node of element.querySelectorAll('[data-render-engine="ssr"]')) {
      const root = node.shadowRoot ?? node;
      for (const input of root.querySelectorAll('.vp-code-group input[type="radio"]:checked')) {
        const title = input.nextElementSibling?.textContent;
        state.codeTabs.delete(input.name);
        if (!input.defaultChecked && title !== undefined && title.length <= 512) {
          state.codeTabs.set(input.name, { id: input.id, title });
          if (state.codeTabs.size > 128) state.codeTabs.delete(state.codeTabs.keys().next().value);
        }
      }
    }
  };
  const restoreCodeTabs = (root, state) => {
    for (const input of root.querySelectorAll('.vp-code-group input[type="radio"]')) {
      const selection = state.codeTabs.get(input.name);
      if (selection?.id === input.id && selection.title === input.nextElementSibling?.textContent) {
        input.checked = true;
      }
    }
  };
  const updateCopyButtons = (root) => {
    const label = t(messages.copyCode);
    for (const button of root.querySelectorAll("button.code-copy[data-code-copy]")) {
      if (button.textContent !== label) button.textContent = label;
      if (button.getAttribute("aria-label") !== label) button.setAttribute("aria-label", label);
    }
  };
  const ensureCssStyle = (root, css) => {
    let style = [...root.children].find((child) =>
      child instanceof HTMLStyleElement && child.hasAttribute("data-maieutics-output-css")
    );
    if (!style) {
      style = document.createElement("style");
      style.setAttribute("data-maieutics-output-css", "");
    }
    if (style.textContent !== css) style.textContent = css;
    return style;
  };
  const ensureRendered = (root, html, reuse) => {
    const next = document.createElement("div");
    next.innerHTML = html;
    updateCopyButtons(next);
    let rendered = reuse
      ? [...root.children].find((child) =>
        child instanceof HTMLDivElement && child.hasAttribute("data-maieutics-rendered")
      )
      : undefined;
    if (!rendered) {
      rendered = document.createElement("div");
      rendered.setAttribute("data-maieutics-rendered", "");
    }
    reconcileChildren(rendered, next.childNodes);
    return rendered;
  };
  const insertBeforeStylesheet = (root, node) => {
    const stylesheet = [...root.children].find((child) =>
      child instanceof Element && child.hasAttribute("data-maieutics-output-stylesheet")
    );
    if (stylesheet) root.insertBefore(node, stylesheet);
    else root.append(node);
  };
  const commitFallbackContent = (target, source) => {
    if (source.shadowRoot && !target.shadowRoot) {
      target.replaceWith(source);
      return source;
    }
    const root = target.shadowRoot ?? target;
    const sourceRoot = source.shadowRoot ?? source;
    const stylesheet = syncOutputStylesheet(root, stylesheetUrl);
    const nodes = [...sourceRoot.childNodes].filter((child) =>
      !(child instanceof Element && child.hasAttribute("data-maieutics-output-stylesheet"))
    ).map((child) => child.cloneNode(true));
    reconcileChildren(root, nodes, stylesheet ? new Set([stylesheet]) : undefined);
    if (stylesheet && stylesheet.parentNode !== root) root.append(stylesheet);
    target.style.cssText = source.style.cssText;
    return target;
  };
  const forgetPending = (id, cancel) => {
    for (const [requestId, request] of pending) {
      if (id !== undefined && request.outputId !== id) continue;
      pending.delete(requestId);
      if (cancel) {
        sendMessage({
          source: "maieutics-output",
          type: "cancel",
          documentId: request.documentId,
          requestId,
        });
      }
    }
  };
  const receive = async (message) => {
    if (message?.source !== "maieutics-output" || typeof message.requestId !== "string") return;
    if (message.type === "copy-result") {
      const copy = copies.get(message.requestId);
      copy?.cleanup();
      if (copy?.button.isConnected) {
        copy.button.textContent = message.ok === true ? t(messages.copied) : t(messages.copyFailed);
        copy.button.disabled = false;
      }
      return;
    }
    let request = pending.get(message.requestId);
    let progress;
    if (message.type === "rendered" && message.streaming === true) {
      const stream = streams.get(message.documentId);
      const revision = typeof message.documentId === "string" &&
          message.requestId.startsWith(`${message.documentId}:`)
        ? Number(message.requestId.slice(message.documentId.length + 1))
        : NaN;
      if (
        !stream || !Number.isSafeInteger(revision) || revision < stream.minimumRevision ||
        revision <= stream.committedRevision || revision > stream.request.revision ||
        typeof message.renderedSource !== "string" || message.renderedSource.length > 200_000 ||
        !stream.text.startsWith(message.renderedSource) ||
        (message.vue !== undefined && !stream.request.assistant)
      ) return;
      request = {
        ...stream.request,
        key: JSON.stringify([
          message.renderedSource,
          undefined,
          undefined,
          stream.request.assistant,
          true,
        ]),
      };
      progress = { stream, revision };
    }
    if (request === undefined || message.documentId !== request.documentId) return;
    pending.delete(message.requestId);
    const state = states.get(request.outputId);
    if (!state || !current(request.outputId, state, request.revision, request.signal)) return;
    const acknowledge = (engine) =>
      sendMessage({
        source: "maieutics-output",
        type: "applied",
        documentId: request.documentId,
        requestId: message.requestId,
        engine,
        ...(engine === "native"
          ? {
            native: {
              headings: (request.fallback.shadowRoot ?? request.fallback).querySelectorAll(
                "h1,h2,h3,h4,h5,h6",
              ).length,
              tables:
                (request.fallback.shadowRoot ?? request.fallback).querySelectorAll("table").length,
              error: request.fallback.dataset.nativeRenderError,
            },
          }
          : {}),
      });
    const updateStatus = (failed = false) => {
      const root = request.node.shadowRoot ?? request.node;
      diagnostics.get(request.node)?.remove();
      diagnostics.delete(request.node);
      const incomplete = failed ||
        (typeof message.renderedSource === "string" && message.renderedSource !== request.text);
      request.node.dataset.renderState = incomplete
        ? (request.streaming ? "pending" : "failed")
        : "ready";
      const labels = {
        unclosed_code_fence: t(messages.fence),
        component_compile_failed: t(messages.componentFailed),
        math_invalid: t(messages.mathInvalid),
        math_limit: t(messages.mathLimit),
      };
      const details = Array.isArray(message.diagnostics)
        ? message.diagnostics.slice(0, 32).filter((item) =>
          labels[item?.code] && Number.isSafeInteger(item.line) && item.line > 0 &&
          Number.isSafeInteger(item.column) && item.column > 0
        ).map((item) => t(messages.location, item.line, item.column, labels[item.code]))
        : [];
      if ((incomplete || details.length) && !request.streaming) {
        const note = document.createElement("div");
        note.dataset.componentDiagnostic = "true";
        note.setAttribute("role", "status");
        note.style.whiteSpace = "pre-wrap";
        note.textContent = [
          ...(incomplete ? [t(messages.incomplete)] : []),
          ...details,
        ].join("\n");
        insertBeforeStylesheet(root, note);
        diagnostics.set(request.node, note);
      }
    };
    const fallback = () => {
      releaseRegion(state.regions.get(request.node));
      state.regions.delete(request.node);
      const oldRoot = request.node.shadowRoot ?? request.node;
      diagnostics.get(request.node)?.remove();
      diagnostics.delete(request.node);
      const oldRetry = [...oldRoot.children].find((child) =>
        child instanceof Element && child.hasAttribute("data-render-retry")
      );
      oldRetry?.remove();
      if (request.node === request.fallback) {
        const stylesheet = syncOutputStylesheet(oldRoot, stylesheetUrl);
        if (stylesheet && stylesheet.parentNode !== oldRoot) oldRoot.append(stylesheet);
      } else {
        request.node = commitFallbackContent(request.node, request.fallback);
      }
      if (request.fallback.dataset.nativeRenderError !== undefined) {
        request.node.dataset.nativeRenderError = request.fallback.dataset.nativeRenderError;
      } else {
        delete request.node.dataset.nativeRenderError;
      }
      delete request.node.dataset.renderEngine;
      state.regions.set(request.node, {
        mode: request.mode,
        key: request.key,
        ready: true,
        fallback: true,
      });
      updateStatus();
      if (!request.streaming) {
        const notice = document.createElement("div");
        notice.dataset.renderRetry = "true";
        notice.setAttribute("role", "status");
        const label = document.createElement("span");
        label.textContent = t(messages.renderUnavailable);
        const retry = document.createElement("button");
        retry.type = "button";
        retry.textContent = t(messages.retryRendering);
        retry.addEventListener("click", () => {
          if (!current(request.outputId, state, request.revision, request.signal)) return;
          retry.disabled = true;
          const requestId = `${request.documentId}:retry-${crypto.randomUUID()}`;
          pending.set(requestId, { ...request, requestId });
          sendMessage({
            source: "maieutics-output",
            type: "render",
            documentId: request.documentId,
            requestId,
            text: request.text,
            ...(request.template ? { template: request.template } : {}),
            ...(request.vue ? { vue: request.vue } : {}),
            ...(request.assistant ? { assistant: true } : {}),
            ...(request.progressive ? { progressive: true } : {}),
            ...(request.replyId ? { replyId: request.replyId } : {}),
          });
        }, { signal: state.lifetime.signal });
        notice.append(label, retry);
        insertBeforeStylesheet(request.node.shadowRoot ?? request.node, notice);
      }
      onCommit(request.outputId);
      acknowledge("native");
    };
    if (message.type === "unavailable") {
      if (request.assistant && state.regions.get(request.node)?.dispose?.update) {
        updateStatus(true);
        acknowledge("vue");
        return;
      }
      fallback();
      return;
    }
    if (
      message.type !== "rendered" || typeof message.html !== "string" ||
      message.html.length > 4_000_000 ||
      typeof message.css !== "string" || message.css.length > 96_000 ||
      states.get(request.outputId)?.revision !== request.revision
    ) return;
    const component = request.vue || (request.assistant && message.vue !== undefined);
    if (
      component && (message.vue?.version !== 1 || typeof message.vue.code !== "string" ||
        message.vue.code.length > 400_000 || message.vue.scopeId !== `data-v-${request.documentId}`)
    ) return;
    const previousRegion = state.regions.get(request.node);
    if (
      request.assistant && previousRegion?.dispose?.update &&
      previousRegion.dispose.state?.() !== "failed" &&
      message.vue?.setupKey === previousRegion.setupKey &&
      typeof message.vue.renderCode === "string"
    ) {
      if (message.vue.renderCode.length > 400_000) return;
      const root = request.node.shadowRoot ?? request.node;
      const style = [...root.children].find((child) =>
        child instanceof HTMLStyleElement && child.hasAttribute("data-maieutics-output-css")
      ) ?? root.querySelector("style");
      if (style.textContent !== message.css) {
        style.textContent = message.css;
      }
      return previousRegion.dispose.update(message.vue.setupKey, message.vue.renderCode).then(
        (applied) => {
          if (
            !applied || states.get(request.outputId) !== state ||
            state.regions.get(request.node) !== previousRegion
          ) {
            return;
          }
          previousRegion.css = message.css;
          if (!current(request.outputId, state, request.revision, request.signal)) {
            return;
          }
          previousRegion.key = request.key;
          updateStatus();
          if (progress) {
            progress.stream.committedRevision = progress.revision;
          }
          onCommit(request.outputId);
          acknowledge("vue");
        },
      ).catch(() => {
        if (
          states.get(request.outputId) === state &&
          state.regions.get(request.node) === previousRegion
        ) {
          style.textContent = previousRegion.css;
          if (current(request.outputId, state, request.revision, request.signal)) {
            updateStatus(true);
          }
        }
      });
    }
    if (component && message.vue.code.length === 0) {
      updateStatus(true);
      return;
    }
    rememberCodeTabs(state.element, state);
    const root = request.node.shadowRoot ?? request.node;
    const reuseRendered = !component && previousRegion !== undefined &&
      previousRegion.fallback !== true && !previousRegion.component &&
      previousRegion.dispose === undefined && request.node.dataset.renderEngine === "ssr";
    releaseRegion(state.regions.get(request.node));
    state.regions.delete(request.node);
    const style = ensureCssStyle(root, message.css);
    const rendered = ensureRendered(root, message.html, reuseRendered);
    const stylesheet = syncOutputStylesheet(root, stylesheetUrl);
    arrangeRootChildren(root, [style, rendered, stylesheet]);
    if (request.node.style.whiteSpace === "pre-wrap") {
      request.node.style.removeProperty("white-space");
    }
    delete request.node.dataset.nativeRenderError;
    restoreCodeTabs(rendered, state);
    const interactions = new AbortController();
    rendered.addEventListener("click", (event) => {
      const copy = event.target instanceof Element
        ? event.target.closest("button.code-copy[data-code-copy]")
        : null;
      if (
        copy !== null && copy.closest(".code-block") && typeof copy.dataset.codeCopy === "string" &&
        copy.dataset.codeCopy.length <= 200000
      ) {
        event.preventDefault();
        event.stopPropagation();
        if (copy.disabled || copies.size >= 32) return;
        const copyId = `copy-${crypto.randomUUID()}`;
        copy.disabled = true;
        const cleanup = () => {
          copies.delete(copyId);
          interactions.signal.removeEventListener("abort", cleanup);
          if (copy.isConnected) copy.disabled = false;
        };
        copies.set(copyId, { button: copy, outputId: request.outputId, cleanup });
        interactions.signal.addEventListener("abort", cleanup, { once: true });
        sendMessage({
          source: "maieutics-output",
          type: "copy",
          requestId: copyId,
          text: copy.dataset.codeCopy,
        });
        return;
      }
      if (event.button !== 0 || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) {
        return;
      }
      const link = event.target instanceof Element ? event.target.closest('a[href^="#"]') : null;
      if (link === null) return;
      event.preventDefault();
      event.stopPropagation();
      let id;
      try {
        id = decodeURIComponent(link.getAttribute("href").slice(1));
      } catch {
        return;
      }
      if (!id) return;
      const target = rendered.querySelector(`#${CSS.escape(id)}`);
      if (target === null) return;
      for (let parent = target.parentElement; parent !== null; parent = parent.parentElement) {
        if (parent instanceof HTMLDetailsElement) parent.open = true;
      }
      target.scrollIntoView({ block: "nearest" });
      target.focus({ preventScroll: true });
    }, { signal: interactions.signal });
    let dispose;
    const mountingRegion = {
      mode: request.mode,
      key: request.key,
      interactions,
      ready: false,
      mounting: !!component,
      component: !!component,
      text: request.text,
      setupKey: message.vue?.setupKey,
      css: message.css,
    };
    state.regions.set(request.node, mountingRegion);
    if (component) {
      try {
        const mounting = mountVue(
          rendered,
          message.vue.code,
          request.assistant && /^[a-f\d]{64}$/.test(message.vue.setupKey ?? "") &&
            typeof message.vue.renderCode === "string" && message.vue.renderCode.length <= 400_000
            ? { setupKey: message.vue.setupKey, renderCode: message.vue.renderCode }
            : undefined,
          AbortSignal.any([
            state.lifetime.signal,
            interactions.signal,
          ]),
        );
        dispose = mounting instanceof Promise ? await mounting : mounting;
        if (
          states.get(request.outputId) !== state ||
          state.regions.get(request.node) !== mountingRegion || interactions.signal.aborted
        ) {
          dispose();
          interactions.abort();
          return;
        }
      } catch {
        if (
          states.get(request.outputId) !== state ||
          state.regions.get(request.node) !== mountingRegion || interactions.signal.aborted
        ) return;
        if (!current(request.outputId, state, request.revision, request.signal)) {
          Object.assign(mountingRegion, { ready: true, mounting: false });
          request.node.dataset.renderEngine = "ssr";
          onCommit(request.outputId);
          acknowledge("ssr");
          return;
        }
        interactions.abort();
        fallback();
        return;
      }
    }
    Object.assign(mountingRegion, { ready: true, mounting: false, dispose });
    const engine = component && dispose?.state?.() !== "failed" ? "vue" : "ssr";
    request.node.dataset.renderEngine = engine;
    if (progress) progress.stream.committedRevision = progress.revision;
    if (current(request.outputId, state, request.revision, request.signal)) updateStatus();
    onCommit(request.outputId);
    // An append may retire the drawing request while retaining this setup and its epoch.
    acknowledge(engine);
  };
  return {
    receive,
    async renderOutput(output, element, signal) {
      if (element.querySelector("style") === null) {
        const style = document.createElement("style");
        style.textContent = STYLE;
        element.appendChild(style);
      }

      const payload = output.value;
      const replyId = typeof output.replyId === "string" ? output.replyId : undefined;
      const assistant = output.kind === "assistant";
      const isVue = output.kind === "vue";
      const vue = isVue && payload?.version === 1 && ["markdown", "sfc"].includes(payload.format)
        ? { version: 1, format: payload.format }
        : undefined;
      const isTemplate = output.kind === "template";
      const template = isTemplate && payload?.version === 1 && typeof payload.source === "string"
        ? { version: 1, bindings: payload.bindings, sourceSealed: payload.sourceSealed }
        : undefined;
      const turn = isVue
        ? {
          text: vue && typeof payload.source === "string"
            ? payload.source
            : "[invalid_vue_component]",
        }
        : isTemplate
        ? { text: template ? payload.source : "[invalid_template]" }
        : payload;
      const streaming = turn.streaming === true && !vue && !template;
      let state = states.get(output.id);
      if (state && state.element !== element) {
        forgetPending(output.id, true);
        releaseState(state);
        state = undefined;
      }
      state ??= {
        lifetime: new AbortController(),
        element,
        openNodes: new Set(),
        documents: [],
        codeTabs: new Map(),
        regions: new Map(),
        revision: 0,
      };
      rememberCodeTabs(element, state);
      state.revision++;
      const revision = state.revision;
      forgetPending(output.id, !streaming && !assistant && !vue && !template);
      states.set(output.id, state);
      if (!streaming) {
        for (const documentId of state.documents) streams.delete(documentId);
      }
      for (const detail of element.querySelectorAll("details.timeline-node")) {
        if (detail.open) state.openNodes.add(detail.dataset.nodeId);
        else state.openNodes.delete(detail.dataset.nodeId);
      }
      const blocks = [];
      const markdownToHtml = (text) => {
        const index = blocks.push(text) - 1;
        return `<div data-markdown-index="${index}"></div>`;
      };
      const markup = render(turn, markdownToHtml, t);
      const content = state.markup === markup && state.content?.parentNode === element
        ? state.content
        : document.createElement("div");
      const retained = content === state.content;
      if (!retained) {
        content.className = "maieutics-turn";
        content.innerHTML = markup;
      }
      const mode = assistant
        ? "assistant"
        : streaming
        ? "streaming"
        : vue
        ? `vue:${vue.format}`
        : template
        ? "template"
        : "markdown";
      const outgoing = [];
      const regions = retained ? state.regions : new Map();
      const hydrate = async (root) => {
        for (const node of root.querySelectorAll("[data-markdown-index]")) {
          if (!current(output.id, state, revision, signal)) return;
          let hidden = false;
          for (
            let detail = node.closest("details");
            detail !== null;
            detail = detail.parentElement?.closest("details") ?? null
          ) {
            if (!detail.open) {
              hidden = true;
              break;
            }
          }
          if (hidden) continue;
          const index = Number(node.getAttribute("data-markdown-index"));
          const key = JSON.stringify([blocks[index], template, vue, assistant, streaming]);
          const previous = regions.get(node);
          if (
            previous?.ready && previous.mode === mode && previous.key === key && !previous.fallback
          ) continue;
          if (previous?.requestRevision === revision || previous?.preparingRevision === revision) {
            continue;
          }
          if (previous?.fallback) {
            const visibleRoot = node.shadowRoot ?? node;
            const oldRetry = [...visibleRoot.children].find((child) =>
              child instanceof Element && child.hasAttribute("data-render-retry")
            );
            oldRetry?.remove();
          }
          const preparing = previous ?? { mode, key };
          preparing.preparingRevision = revision;
          regions.set(node, preparing);
          const fallback = document.createElement("div");
          fallback.dataset.markdownIndex = String(index);
          try {
            await renderMarkdown(blocks[index], fallback, {
              outputId: output.id,
              index,
              metadata: output.metadata,
              signal,
            });
          } catch (error) {
            // A failed native renderer may already have attached a shadow root.
            (fallback.shadowRoot ?? fallback).replaceChildren(
              document.createTextNode(blocks[index]),
            );
            fallback.style.whiteSpace = "pre-wrap";
            fallback.dataset.nativeRenderError = error instanceof Error ? error.name : "Error";
          }
          if (!current(output.id, state, revision, signal)) return;
          const reply = !offline && node.closest(".assistant-reply");
          let target = node;
          const keepMount = previous?.mounting && assistant && previous.mode === mode &&
            blocks[index].startsWith(previous.text);
          if (keepMount) previous.text = blocks[index];
          if (!reply) {
            releaseRegion(previous);
            regions.delete(node);
            if (previous?.ready) {
              target = commitFallbackContent(node, fallback);
            } else {
              node.replaceWith(fallback);
              target = fallback;
            }
            regions.set(target, { mode, key, ready: true });
            continue;
          }
          if (!previous?.ready && !keepMount) {
            releaseRegion(previous);
            regions.delete(node);
            node.replaceWith(fallback);
            target = fallback;
            regions.set(target, { mode, key, ready: true, fallback: true });
          }
          const region = regions.get(target);
          region.requestRevision = revision;
          const documentId = state.documents[index] ??= `md-${crypto.randomUUID()}`;
          const requestId = `${documentId}:${revision}`;
          const request = {
            vue,
            assistant,
            text: blocks[index],
            progressive: assistant && (streaming || previous?.dispose?.update !== undefined ||
              previous?.mounting && /^[a-f\d]{64}$/.test(previous.setupKey ?? "")),
            streaming,
            mode,
            key,
            signal,
            fallback,
            outputId: output.id,
            replyId,
            documentId,
            revision,
            node: target,
          };
          if (streaming) {
            const previousStream = streams.get(documentId);
            const append = previousStream && blocks[index].startsWith(previousStream.text);
            streams.set(documentId, {
              request,
              text: blocks[index],
              minimumRevision: append ? previousStream.minimumRevision : revision,
              committedRevision: append ? previousStream.committedRevision : 0,
            });
          }
          outgoing.push({
            request,
            message: {
              source: "maieutics-output",
              type: "render",
              requestId,
              documentId,
              text: blocks[index],
              ...(template ? { template } : {}),
              ...(vue ? { vue } : {}),
              ...(assistant ? { assistant: true } : {}),
              ...(request.progressive ? { progressive: true } : {}),
              ...(streaming ? { streaming: true } : {}),
              ...(replyId ? { replyId } : {}),
            },
          });
        }
      };
      const flush = () => {
        if (!current(output.id, state, revision, signal)) return;
        for (const { request, message } of outgoing.splice(0)) {
          pending.set(message.requestId, request);
          sendMessage(message);
        }
      };
      // Prepare the native representation without clearing the visible committed document.
      // Restore expanded activity before hydration, otherwise its Markdown is intentionally deferred.
      for (const detail of content.querySelectorAll("details.timeline-node")) {
        detail.open = state.openNodes.has(detail.dataset.nodeId);
      }
      await hydrate(content);
      if (!current(output.id, state, revision, signal)) return;
      if (!retained) {
        // Prepared replacement boundaries cannot reuse setup readiness from the
        // still-visible document, even if its mount completed during hydration.
        if (state.content) {
          for (const documentId of state.documents) {
            sendMessage({ source: "maieutics-output", type: "cancel", documentId });
          }
        }
        for (const region of state.regions.values()) releaseRegion(region);
        state.regions = regions;
        if (state.content?.parentNode === element) state.content.replaceWith(content);
        else {
          element.querySelectorAll(".maieutics-turn").forEach((node) => node.remove());
          element.appendChild(content);
        }
      }
      state.content = content;
      state.markup = markup;
      state.interactions?.abort();
      state.interactions = new AbortController();
      for (const detail of content.querySelectorAll("details.timeline-node")) {
        detail.open = state.openNodes.has(detail.dataset.nodeId);
        detail.addEventListener("toggle", () => {
          if (!detail.isConnected) return;
          if (detail.open) {
            state.openNodes.add(detail.dataset.nodeId);
            void hydrate(detail).then(flush).catch(() =>
              console.error("Output Markdown hydration failed.")
            );
          } else state.openNodes.delete(detail.dataset.nodeId);
        }, { signal: state.interactions.signal });
      }
      flush();
      onCommit(output.id);
    },
    disposeOutput(id) {
      for (const copy of copies.values()) {
        if (id === undefined || copy.outputId === id) copy.cleanup();
      }
      forgetPending(id, true);
      if (id === undefined) {
        for (const state of states.values()) {
          releaseState(state);
        }
        states.clear();
      } else {
        const state = states.get(id);
        if (state) releaseState(state);
        states.delete(id);
      }
    },
  };
}

export { render as renderTurn, subagentsHtml as renderSubagents };

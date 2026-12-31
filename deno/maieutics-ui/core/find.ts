/** DOM-range search and custom highlight ownership for one conversation history surface. */

const secondaryHighlightName = "maieutics-find-secondary";
const activeHighlightName = "maieutics-find-active";
const blockTags = new Set([
  "ARTICLE",
  "ASIDE",
  "BLOCKQUOTE",
  "DD",
  "DETAILS",
  "DIV",
  "DL",
  "DT",
  "FIGCAPTION",
  "FIGURE",
  "FOOTER",
  "H1",
  "H2",
  "H3",
  "H4",
  "H5",
  "H6",
  "HEADER",
  "HR",
  "LI",
  "MAIN",
  "NAV",
  "OL",
  "P",
  "PRE",
  "SECTION",
  "SUMMARY",
  "TABLE",
  "TBODY",
  "TD",
  "TFOOT",
  "TH",
  "THEAD",
  "TR",
  "UL",
]);
const skippedTags = new Set(["LINK", "META", "NOSCRIPT", "SCRIPT", "STYLE", "TEMPLATE"]);

interface TextSegment {
  readonly node: Text;
  readonly start: number;
  readonly end: number;
}

interface HighlightLike {
  priority: number;
  add(range: AbstractRange): unknown;
}

type HighlightConstructor = new (...ranges: AbstractRange[]) => HighlightLike;

interface HighlightRegistryLike {
  set(name: string, highlight: HighlightLike): unknown;
  delete(name: string): unknown;
}

function highlightRegistry():
  | { registry: HighlightRegistryLike; Highlight: HighlightConstructor }
  | undefined {
  const host = globalThis as {
    CSS?: { highlights?: HighlightRegistryLike };
    Highlight?: HighlightConstructor;
  };
  return host.CSS?.highlights && host.Highlight
    ? { registry: host.CSS.highlights, Highlight: host.Highlight }
    : undefined;
}

function escapeRegExp(value: string): string {
  return value.replace(/[.*+?^${}()|[\]\\]/g, "\\$&");
}

function highlightRuleText(): string | undefined {
  const rules = new Set<string>();
  const visit = (list: CSSRuleList) => {
    for (const rule of Array.from(list)) {
      const selector = (rule as CSSStyleRule).selectorText;
      if (
        typeof selector === "string" &&
        (selector.includes(`::highlight(${activeHighlightName})`) ||
          selector.includes(`::highlight(${secondaryHighlightName})`))
      ) {
        rules.add(rule.cssText);
      }
      const nested = (rule as { cssRules?: CSSRuleList }).cssRules;
      if (nested) visit(nested);
    }
  };
  for (const sheet of Array.from(document.styleSheets)) {
    try {
      visit(sheet.cssRules);
    } catch { /* Cross-origin stylesheets do not expose their rules. */ }
  }
  return rules.size ? [...rules].join("\n") : undefined;
}

function collectText(root: Node): { text: string; segments: TextSegment[] } {
  let text = "";
  const segments: TextSegment[] = [];
  const separator = () => {
    text += "\n";
  };
  const visit = (node: Node) => {
    if (node.nodeType === Node.TEXT_NODE) {
      const value = (node as Text).data;
      if (!value) return;
      const start = text.length;
      text += value;
      segments.push({ node: node as Text, start, end: text.length });
      return;
    }
    if (node.nodeType === Node.DOCUMENT_FRAGMENT_NODE) {
      for (const child of node.childNodes) visit(child);
      return;
    }
    if (node.nodeType !== Node.ELEMENT_NODE) return;
    const element = node as Element;
    const tag = element.tagName;
    if (skippedTags.has(tag)) return;
    if (element.hasAttribute("hidden") || element.getAttribute("aria-hidden") === "true") return;
    const token = tag === "SPAN" && !element.hasAttribute("style") &&
      !element.hasAttribute("class") &&
      element.closest("pre.shiki code");
    const style = token ? undefined : globalThis.getComputedStyle?.(element);
    if (style && (style.display === "none" || style.visibility === "hidden")) return;
    if (tag === "BR") {
      separator();
      return;
    }
    if (tag === "DETAILS" && !(element as HTMLDetailsElement).open) {
      for (const child of element.children) {
        if (child.tagName === "SUMMARY") visit(child);
      }
      return;
    }
    const block = blockTags.has(tag);
    if (block) separator();
    const shadow = element.shadowRoot;
    if (shadow) {
      for (const child of shadow.childNodes) visit(child);
    } else if (tag === "SLOT") {
      const assigned = (element as HTMLSlotElement).assignedNodes({ flatten: true });
      for (const child of assigned.length ? assigned : element.childNodes) visit(child);
    } else {
      for (const child of element.childNodes) visit(child);
    }
    if (block) separator();
  };
  visit(root);
  return { text, segments };
}

function segmentAt(segments: readonly TextSegment[], offset: number): TextSegment | undefined {
  let low = 0;
  let high = segments.length - 1;
  while (low <= high) {
    const middle = (low + high) >> 1;
    const segment = segments[middle];
    if (offset < segment.start) high = middle - 1;
    else if (offset >= segment.end) low = middle + 1;
    else return segment;
  }
  return undefined;
}

/** Finds query occurrences in visible text, crossing inline markup and open shadow roots. */
export function findTextMatches(root: Node, query: string): Range[] {
  if (!query) return [];
  const { text, segments } = collectText(root);
  if (!text || !segments.length) return [];
  const pattern = new RegExp(escapeRegExp(query), "giu");
  const ranges: Range[] = [];
  for (const match of text.matchAll(pattern)) {
    if (!match[0]) continue;
    const start = match.index;
    const end = start + match[0].length;
    const first = segmentAt(segments, start);
    const last = segmentAt(segments, end - 1);
    if (!first || !last || first.node.getRootNode() !== last.node.getRootNode()) continue;
    const range = document.createRange();
    range.setStart(first.node, start - first.start);
    range.setEnd(last.node, end - last.start);
    ranges.push(range);
  }
  return ranges;
}

/** Owns the active and secondary registrations for one mounted history surface. */
export class ConversationFindHighlights {
  #styledRoots = new Set<ShadowRoot>();
  #linkedRoots = new Map<ShadowRoot, HTMLLinkElement>();
  #styleSheet: CSSStyleSheet | undefined;
  readonly #stylesheetUrl: string | undefined;

  constructor(stylesheetUrl?: string) {
    this.#stylesheetUrl = stylesheetUrl;
  }

  /** Returns false when the host browser does not support the CSS Custom Highlight API. */
  apply(active: Range | undefined, secondary: readonly Range[]): boolean {
    const support = highlightRegistry();
    if (!support) {
      this.clear();
      return false;
    }
    const roots = new Set<ShadowRoot>();
    for (const range of active ? [...secondary, active] : secondary) {
      const root = range.startContainer.getRootNode();
      if (root instanceof ShadowRoot) roots.add(root);
    }
    this.#syncShadowStyles(roots);
    if (secondary.length) {
      const highlight = new support.Highlight();
      for (const range of secondary) highlight.add(range);
      support.registry.set(secondaryHighlightName, highlight);
    } else support.registry.delete(secondaryHighlightName);
    if (active) {
      const highlight = new support.Highlight();
      highlight.priority = 1;
      highlight.add(active);
      support.registry.set(activeHighlightName, highlight);
    } else support.registry.delete(activeHighlightName);
    return true;
  }

  clear(): void {
    const support = highlightRegistry();
    support?.registry.delete(secondaryHighlightName);
    support?.registry.delete(activeHighlightName);
    this.#removeShadowStyles();
  }

  dispose(): void {
    this.clear();
    this.#styleSheet = undefined;
  }

  #syncShadowStyles(roots: ReadonlySet<ShadowRoot>): void {
    const sheet = this.#shadowStyleSheet();
    if (sheet) {
      for (const [root, link] of this.#linkedRoots) {
        if (link.parentNode === root) link.remove();
      }
      this.#linkedRoots.clear();
      for (const root of this.#styledRoots) {
        if (roots.has(root)) continue;
        root.adoptedStyleSheets = root.adoptedStyleSheets.filter((candidate) =>
          candidate !== sheet
        );
      }
      for (const root of roots) {
        if (!root.adoptedStyleSheets.includes(sheet)) {
          root.adoptedStyleSheets = [...root.adoptedStyleSheets, sheet];
        }
      }
      this.#styledRoots = new Set(roots);
      return;
    }
    if (this.#styleSheet) {
      for (const root of this.#styledRoots) {
        root.adoptedStyleSheets = root.adoptedStyleSheets.filter((candidate) =>
          candidate !== this.#styleSheet
        );
      }
      this.#styledRoots.clear();
    }
    if (!this.#stylesheetUrl) {
      for (const link of this.#linkedRoots.values()) link.remove();
      this.#linkedRoots.clear();
      return;
    }
    for (const [root, link] of [...this.#linkedRoots]) {
      if (!roots.has(root)) {
        link.remove();
        this.#linkedRoots.delete(root);
      } else if (link.parentNode !== root) {
        root.append(link);
      }
    }
    for (const root of roots) {
      if (this.#linkedRoots.has(root)) continue;
      const link = document.createElement("link");
      link.rel = "stylesheet";
      link.href = this.#stylesheetUrl;
      link.dataset.maieuticsFindStyle = "true";
      root.append(link);
      this.#linkedRoots.set(root, link);
    }
  }

  #removeShadowStyles(): void {
    if (this.#styleSheet) {
      for (const root of this.#styledRoots) {
        root.adoptedStyleSheets = root.adoptedStyleSheets.filter((sheet) =>
          sheet !== this.#styleSheet
        );
      }
    }
    this.#styledRoots.clear();
    for (const link of this.#linkedRoots.values()) link.remove();
    this.#linkedRoots.clear();
  }

  #shadowStyleSheet(): CSSStyleSheet | undefined {
    if (this.#styleSheet) return this.#styleSheet;
    if (typeof CSSStyleSheet !== "function" || !("adoptedStyleSheets" in ShadowRoot.prototype)) {
      return undefined;
    }
    const css = highlightRuleText();
    if (!css) return undefined;
    const sheet = new CSSStyleSheet();
    sheet.replaceSync(css);
    this.#styleSheet = sheet;
    return sheet;
  }
}

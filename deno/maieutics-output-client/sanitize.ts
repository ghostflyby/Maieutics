/// <reference lib="dom" />
/// <reference lib="dom.iterable" />

const svgNamespace = "http://www.w3.org/2000/svg";
const xlinkNamespace = "http://www.w3.org/1999/xlink";
const allowedSvgTags = new Map<string, string>([
  ["svg", "svg"],
  ["g", "g"],
  ["path", "path"],
  ["circle", "circle"],
  ["ellipse", "ellipse"],
  ["line", "line"],
  ["polygon", "polygon"],
  ["polyline", "polyline"],
  ["rect", "rect"],
  ["text", "text"],
  ["tspan", "tspan"],
  ["defs", "defs"],
  ["symbol", "symbol"],
  ["use", "use"],
  ["title", "title"],
  ["desc", "desc"],
  ["clippath", "clipPath"],
  ["lineargradient", "linearGradient"],
  ["radialgradient", "radialGradient"],
  ["stop", "stop"],
]);
const allowedSvgAttributes = new Map<string, string>([
  ["id", "id"],
  ["class", "class"],
  ["title", "title"],
  ["role", "role"],
  ["tabindex", "tabindex"],
  ["aria-label", "aria-label"],
  ["aria-hidden", "aria-hidden"],
  ["width", "width"],
  ["height", "height"],
  ["viewbox", "viewBox"],
  ["d", "d"],
  ["x", "x"],
  ["y", "y"],
  ["x1", "x1"],
  ["x2", "x2"],
  ["y1", "y1"],
  ["y2", "y2"],
  ["cx", "cx"],
  ["cy", "cy"],
  ["r", "r"],
  ["rx", "rx"],
  ["ry", "ry"],
  ["fill", "fill"],
  ["fill-opacity", "fill-opacity"],
  ["fill-rule", "fill-rule"],
  ["stroke", "stroke"],
  ["stroke-width", "stroke-width"],
  ["stroke-linecap", "stroke-linecap"],
  ["stroke-linejoin", "stroke-linejoin"],
  ["stroke-dasharray", "stroke-dasharray"],
  ["stroke-dashoffset", "stroke-dashoffset"],
  ["stroke-opacity", "stroke-opacity"],
  ["transform", "transform"],
  ["points", "points"],
  ["opacity", "opacity"],
  ["offset", "offset"],
  ["stop-color", "stop-color"],
  ["clip-path", "clip-path"],
  ["preserveaspectratio", "preserveAspectRatio"],
  ["text-anchor", "text-anchor"],
  ["dominant-baseline", "dominant-baseline"],
  ["font-size", "font-size"],
  ["font-family", "font-family"],
  ["font-weight", "font-weight"],
  ["dx", "dx"],
  ["dy", "dy"],
  ["rotate", "rotate"],
  ["href", "href"],
  ["xlink:href", "xlink:href"],
]);
const blockedSvgTags = new Set([
  "script",
  "style",
  "foreignobject",
  "iframe",
  "object",
  "embed",
  "image",
  "a",
  "animate",
  "animatemotion",
  "animatetransform",
  "set",
]);

const localReference = /^#[A-Za-z0-9_.:-]+$/;

export function sanitizeSvg(value: string): SVGSVGElement | undefined {
  if (value.length === 0 || value.length > 256_000) return undefined;
  let parsed: Document;
  try {
    parsed = new DOMParser().parseFromString(value, "image/svg+xml");
  } catch {
    return undefined;
  }
  if (parsed.querySelector("parsererror")) return undefined;
  const root = parsed.documentElement;
  if (!root || root.localName.toLowerCase() !== "svg") return undefined;
  let count = 0;
  const copy = (node: Node, depth: number): Node | undefined => {
    if (++count > 4096 || depth > 64) throw new Error("svg_limit");
    if (node.nodeType === Node.TEXT_NODE) return document.createTextNode(node.textContent ?? "");
    if (node.nodeType !== Node.ELEMENT_NODE) return undefined;
    const element = node as Element;
    const tag = element.localName.toLowerCase();
    const canonicalTag = allowedSvgTags.get(tag);
    if (blockedSvgTags.has(tag) || canonicalTag === undefined) return undefined;
    const clean = document.createElementNS(svgNamespace, canonicalTag);
    for (const attribute of element.attributes) {
      const key = attribute.name.toLowerCase();
      const canonicalAttribute = allowedSvgAttributes.get(key);
      if (canonicalAttribute === undefined) continue;
      const raw = attribute.value.trim();
      if (key === "href" || key === "xlink:href") {
        if (!localReference.test(raw)) continue;
        if (key === "xlink:href") clean.setAttributeNS(xlinkNamespace, canonicalAttribute, raw);
        else clean.setAttribute(canonicalAttribute, raw);
        continue;
      }
      const compact = [...raw].filter((character) => {
        const code = character.codePointAt(0) ?? 0;
        return code > 0x20 && code !== 0x7f;
      }).join("").toLowerCase();
      if (
        compact.includes("javascript:") || compact.includes("vbscript:") ||
        compact.includes("data:") || compact.includes("expression(")
      ) continue;
      if (
        compact.includes("url(") &&
        !/^url\(\s*['"]?#[a-z0-9_.:-]+['"]?\s*\)$/.test(raw.toLowerCase())
      ) continue;
      clean.setAttribute(canonicalAttribute, raw);
    }
    for (const child of element.childNodes) {
      const copied = copy(child, depth + 1);
      if (copied !== undefined) clean.appendChild(copied);
    }
    return clean;
  };
  try {
    return copy(root, 0) as SVGSVGElement | undefined;
  } catch {
    return undefined;
  }
}

export const htmlTags = new Set(
  "a abbr article aside b blockquote br button caption code col colgroup dd del details div dl dt em fieldset figcaption figure footer h1 h2 h3 h4 h5 h6 header hr i img input kbd label legend li main mark nav ol option optgroup p pre progress s section select small span strong sub summary sup table tbody td textarea th thead time tr u ul"
    .split(" "),
);
export const svgTags = new Set(allowedSvgTags.keys());
const attributes = new Set(
  "id class title role tabindex disabled checked selected multiple value type name placeholder readonly required min max step rows cols width height alt open colspan rowspan scope for autocomplete viewbox d x y x1 x2 y1 y2 cx cy r rx ry fill stroke stroke-width stroke-linecap stroke-linejoin transform points opacity offset stop-color clip-path preserveaspectratio xmlns focusable xmlns:xlink hidden"
    .split(" "),
);
function record(value: unknown): value is Record<string, unknown> {
  return !!value && typeof value === "object" && !Array.isArray(value);
}
/** Check the batch before applying mutations, without allocating a second copy of its text. */
function safeUrl(value: string, image = false) {
  return image
    ? /^(blob:|data:image\/(?:png|jpeg|webp|gif)[;,])/.test(value)
    : value.startsWith("#") || /^(https?:)\/\//i.test(value);
}
export function setProp(node: Element, key: string, value: unknown) {
  key = key.replace(/^[.^]/, "");
  if (key === "selectedValues" && node instanceof HTMLSelectElement && Array.isArray(value)) {
    const selected = new Set(value.map(String));
    for (const option of node.options) option.selected = selected.has(option.value);
    return;
  }
  if (key === "textContent") {
    node.textContent = String(value ?? "");
    return;
  }
  if (key === "innerHTML") {
    if (typeof value !== "string" || value.length > 256_000) {
      throw new Error("component_html_limit");
    }
    node.replaceChildren(safeHtml(value, node.namespaceURI === svgNamespace));
    return;
  }
  if (key === "style") {
    const style = typeof value === "string"
      ? value
      : record(value)
      ? Object.entries(value).map(([name, item]) =>
        `${name.replace(/[A-Z]/g, (letter) => `-${letter.toLowerCase()}`)}:${
          Array.isArray(item) ? item.at(-1) : item
        }`
      ).join(";")
      : "";
    if (style.length > 16_000 || /url\s*\(|@import|expression\s*\(/i.test(style)) {
      throw new Error("component_style_policy");
    }
    node.setAttribute("style", style);
    return;
  }
  if (key === "href" || key === "src" || key === "xlink:href") {
    if (value == null || value === false) {
      node.removeAttribute(key);
      return;
    }
    if (typeof value !== "string" || value.length > 256_000 || !safeUrl(value, key === "src")) {
      throw new Error("component_url_policy");
    }
    if (node.namespaceURI === svgNamespace) {
      if (!localReference.test(value)) throw new Error("component_url_policy");
      if (key === "xlink:href") node.setAttributeNS(xlinkNamespace, key, value);
      else node.setAttribute(key, value);
    } else node.setAttribute(key, value);
    return;
  }
  const lower = key.toLowerCase();
  if (
    ["fill", "stroke", "clip-path"].includes(lower) && typeof value === "string" &&
    /url\s*\(/i.test(value) && !/^url\(#[a-zA-Z0-9_-]+\)$/.test(value)
  ) throw new Error("component_url_policy");
  if (!attributes.has(lower) && !/^(aria|data)-[a-z\d_-]+$/i.test(key)) {
    throw new Error("component_attribute_policy");
  }
  if (
    typeof value === "function" || value && typeof value === "object" ||
    String(value ?? "").length > 64_000
  ) throw new Error("component_attribute_limit");
  if (
    node instanceof HTMLInputElement && lower === "type" &&
    ["file", "image"].includes(String(value))
  ) throw new Error("component_input_policy");
  if (
    lower === "value" &&
    (node instanceof HTMLInputElement || node instanceof HTMLTextAreaElement ||
      node instanceof HTMLSelectElement)
  ) {
    const next = String(value ?? "");
    if (node.value !== next) node.value = next;
    return;
  }
  if (lower === "checked" && node instanceof HTMLInputElement) node.checked = value === true;
  if (lower === "disabled" && "disabled" in node) {
    (node as HTMLButtonElement).disabled = value === true;
  }
  if (value == null || value === false) node.removeAttribute(key);
  else node.setAttribute(key, value === true ? "" : String(value));
}
export function safeHtml(html: string, svg = false): DocumentFragment {
  const parsed = new DOMParser().parseFromString(svg ? `<svg>${html}</svg>` : html, "text/html");
  let count = 0;
  const copy = (node: Node, depth = 0): Node => {
    if (++count > 4096 || depth > 64) throw new Error("component_node_limit");
    if (node.nodeType === Node.TEXT_NODE) return document.createTextNode(node.textContent ?? "");
    if (node.nodeType === Node.COMMENT_NODE) return document.createComment("");
    if (!(node instanceof Element)) throw new Error("component_node_policy");
    const isSvg = node.namespaceURI === svgNamespace;
    if (!(isSvg ? svgTags : htmlTags).has(node.localName.toLowerCase())) {
      throw new Error("component_element_policy");
    }
    const next = isSvg
      ? document.createElementNS(node.namespaceURI, node.localName)
      : document.createElement(node.localName);
    for (const attribute of node.attributes) setProp(next, attribute.name, attribute.value);
    for (const child of node.childNodes) next.appendChild(copy(child, depth + 1));
    return next;
  };
  const fragment = document.createDocumentFragment();
  for (
    const child of (svg ? parsed.body.firstElementChild?.childNodes ?? [] : parsed.body.childNodes)
  ) fragment.appendChild(copy(child));
  return fragment;
}

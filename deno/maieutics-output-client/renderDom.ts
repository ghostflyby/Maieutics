/** Keep one host stylesheet attached to a render root across content updates. */
export function syncOutputStylesheet(
  root: ShadowRoot | Element,
  url: string | undefined,
): HTMLLinkElement | undefined {
  const existing = [...root.children].find((child): child is HTMLLinkElement =>
    child instanceof HTMLLinkElement && child.hasAttribute("data-maieutics-output-stylesheet")
  );
  if (!url) {
    existing?.remove();
    return undefined;
  }
  if (existing) {
    if (existing.getAttribute("href") !== url) existing.setAttribute("href", url);
    return existing;
  }
  const link = document.createElement("link");
  link.rel = "stylesheet";
  link.href = url;
  link.setAttribute("data-maieutics-output-stylesheet", "");
  return link;
}

/** Arrange persistent root layers without detaching nodes that keep their relative order. */
export function arrangeRootChildren(root: Node, desired: readonly (Node | undefined)[]): void {
  const keep = new Set(desired.filter((node): node is Node => node !== undefined));
  for (const child of [...root.childNodes]) {
    if (!keep.has(child)) root.removeChild(child);
  }
  let previous: Node | undefined;
  for (const node of desired) {
    if (!node) continue;
    const reference = previous?.nextSibling ?? root.firstChild ?? null;
    if (node.parentNode !== root || node !== reference) root.insertBefore(node, reference);
    previous = node;
  }
}

function compatibleNodes(left: Node, right: Node): boolean {
  if (left.nodeType !== right.nodeType) return false;
  if (left.nodeType !== Node.ELEMENT_NODE) return true;
  const oldElement = left as Element;
  const newElement = right as Element;
  return oldElement.namespaceURI === newElement.namespaceURI &&
    oldElement.nodeName === newElement.nodeName;
}

const detailsDefaults = new WeakMap<Element, boolean>();

function rememberDetailsDefaults(node: Node): void {
  if (node.nodeType !== Node.ELEMENT_NODE) return;
  const element = node as Element;
  if (element instanceof HTMLDetailsElement) {
    detailsDefaults.set(element, element.open);
  }
  for (const child of element.children) rememberDetailsDefaults(child);
}

function patchNode(target: Node, source: Node): void {
  if (
    target.nodeType === Node.TEXT_NODE || target.nodeType === Node.CDATA_SECTION_NODE ||
    target.nodeType === Node.COMMENT_NODE
  ) {
    if (target.nodeValue !== source.nodeValue) target.nodeValue = source.nodeValue;
    return;
  }
  if (target.nodeType !== Node.ELEMENT_NODE) return;
  const oldElement = target as Element;
  const newElement = source as Element;
  const details = oldElement instanceof HTMLDetailsElement ? oldElement : undefined;
  const detailsDefault = details === undefined ? undefined : detailsDefaults.get(details);
  const preserveOpen = details !== undefined && detailsDefault !== undefined &&
    details.open !== detailsDefault;
  const input = oldElement instanceof HTMLInputElement &&
      (oldElement.type === "checkbox" || oldElement.type === "radio")
    ? oldElement
    : undefined;
  const preserveChecked = input !== undefined && input.checked !== input.defaultChecked;
  for (const attribute of [...oldElement.attributes]) {
    if (preserveOpen && attribute.name === "open") continue;
    if (preserveChecked && attribute.name === "checked") continue;
    if (!newElement.hasAttributeNS(attribute.namespaceURI, attribute.localName)) {
      oldElement.removeAttributeNS(attribute.namespaceURI, attribute.localName);
    }
  }
  for (const attribute of [...newElement.attributes]) {
    if (preserveOpen && attribute.name === "open") continue;
    if (preserveChecked && attribute.name === "checked") continue;
    if (
      oldElement.getAttributeNS(attribute.namespaceURI, attribute.localName) !== attribute.value
    ) {
      oldElement.setAttributeNS(attribute.namespaceURI, attribute.name, attribute.value);
    }
  }
  if (details !== undefined && !preserveOpen) {
    details.open = details.hasAttribute("open");
    detailsDefaults.set(details, details.open);
  }
  if (input !== undefined && !preserveChecked) {
    input.checked = input.hasAttribute("checked");
  }
  reconcileChildren(oldElement, newElement.childNodes);
}

/** Reconcile rendered children in place so unchanged nodes retain scroll, selection and user state. */
export function reconcileChildren(
  parent: Node,
  incoming: Iterable<ChildNode>,
  protectedNodes?: ReadonlySet<Node>,
): void {
  const next = [...incoming];
  const previous = [...parent.childNodes].filter((child) => !protectedNodes?.has(child));
  if (
    previous.length === 1 && next.length === 1 && previous[0] instanceof Element &&
    previous[0].classList.contains("maieutics-output") && compatibleNodes(previous[0], next[0])
  ) {
    patchNode(previous[0], next[0]);
    return;
  }
  let prefix = 0;
  while (
    prefix < previous.length && prefix < next.length &&
    previous[prefix].isEqualNode(next[prefix])
  ) prefix++;
  let suffix = 0;
  while (
    previous.length - suffix > prefix && next.length - suffix > prefix &&
    (previous.length !== next.length || previous.length - suffix > prefix + 1) &&
    previous[previous.length - 1 - suffix].isEqualNode(next[next.length - 1 - suffix])
  ) suffix++;
  const oldMiddle = previous.slice(prefix, previous.length - suffix);
  const newMiddle = next.slice(prefix, next.length - suffix);
  const suffixAnchor = suffix > 0 ? previous[previous.length - suffix] : null;
  const protectedAnchor = protectedNodes
    ? [...parent.childNodes].find((child) => protectedNodes.has(child)) ?? null
    : null;
  const anchor = suffixAnchor ?? protectedAnchor;
  const insert = (node: Node) => {
    if (anchor?.parentNode === parent) parent.insertBefore(node, anchor);
    else parent.appendChild(node);
  };
  const total = Math.max(oldMiddle.length, newMiddle.length);
  for (let index = 0; index < total; index++) {
    const oldNode = oldMiddle[index];
    const newNode = newMiddle[index];
    if (oldNode && newNode) {
      if (compatibleNodes(oldNode, newNode)) patchNode(oldNode, newNode);
      else {
        rememberDetailsDefaults(newNode);
        parent.replaceChild(newNode, oldNode);
      }
    } else if (newNode) {
      rememberDetailsDefaults(newNode);
      insert(newNode);
    } else if (oldNode) parent.removeChild(oldNode);
  }
}

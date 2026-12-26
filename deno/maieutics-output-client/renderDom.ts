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
  const preserveOpen = oldElement instanceof HTMLDetailsElement;
  const preserveChecked = oldElement instanceof HTMLInputElement &&
    (oldElement.type === "checkbox" || oldElement.type === "radio");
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
      oldElement.setAttributeNS(attribute.namespaceURI, attribute.localName, attribute.value);
    }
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
  const anchor = protectedNodes
    ? [...parent.childNodes].find((child) => protectedNodes.has(child)) ?? null
    : null;
  const insert = (node: Node) => {
    if (anchor?.parentNode === parent) parent.insertBefore(node, anchor);
    else parent.appendChild(node);
  };
  const total = Math.max(previous.length, next.length);
  for (let index = 0; index < total; index++) {
    const oldNode = previous[index];
    const newNode = next[index];
    if (oldNode && newNode) {
      if (compatibleNodes(oldNode, newNode)) patchNode(oldNode, newNode);
      else parent.replaceChild(newNode, oldNode);
    } else if (newNode) insert(newNode);
    else if (oldNode) parent.removeChild(oldNode);
  }
}

/** Accept only a kernel-issued relative mount for the selected plugin. */
export function pluginPagePath(value: unknown, id: string): string | undefined {
  if (!id || id === "." || id === ".." || /[/\\%?#]/.test(id) || typeof value !== "string") return;
  const encoded = encodeURIComponent(id).replace(
    /[!'()*]/g,
    (char) => "%" + char.charCodeAt(0).toString(16).toUpperCase(),
  );
  const prefix = `/plugin-ui/${encoded}/`;
  if (
    !value.startsWith(prefix) ||
    !/^\d+(?:-[0-9a-f]{16})?-[0-9a-f]{64}\/$/.test(value.slice(prefix.length))
  ) {
    return;
  }
  return value;
}

/** Whether a plugin's approval state may expose interactive plugin surfaces. */
export function pluginApprovalActive(state: string | undefined): boolean {
  return state === "Approved" || state === "Exempt" || state === "BuiltIn";
}

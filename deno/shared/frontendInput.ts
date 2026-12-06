/** Provider-neutral frontend v1 input. Binary data travels only through object ingestion. */
export type InputContext =
  | { readonly kind: "skill"; readonly name: string }
  | {
    readonly kind: "prompt";
    readonly serverId: string;
    readonly name: string;
    readonly arguments?: Readonly<Record<string, string>>;
  }
  | {
    readonly kind: "object";
    readonly sha256: string;
    readonly mediaType: string;
    readonly name: string;
  };

export interface StructuredInput {
  readonly text: string;
  readonly context?: readonly InputContext[];
}

export interface SkillChoice {
  name: string;
  description: string;
}
export interface PromptChoice {
  serverId: string;
  name: string;
  description?: string;
  referencable: boolean;
  arguments: readonly { name: string; description?: string; required: boolean }[];
}
export interface CommandCompletion {
  tokenStart: number;
  tokenEnd: number;
  matches: readonly string[];
}

/** Validate host bridge input before allocating files, dispatching requests, or retaining drafts. */
export function readStructuredInput(value: unknown): StructuredInput {
  if (!value || typeof value !== "object") throw new Error("invalid_input");
  const input = value as StructuredInput;
  if (
    typeof input.text !== "string" || input.text.length > 32_000 ||
    (input.context !== undefined && (!Array.isArray(input.context) || input.context.length > 64))
  ) {
    throw new Error("invalid_input");
  }
  const context = (input.context ?? []).map((item): InputContext => {
    if (!item || typeof item !== "object") throw new Error("invalid_context");
    if (
      item.kind === "skill" && typeof item.name === "string" &&
      /^[a-z0-9][a-z0-9-]{0,63}$/.test(item.name)
    ) {
      return Object.freeze({ kind: "skill", name: item.name });
    }
    if (
      item.kind === "prompt" && typeof item.serverId === "string" && item.serverId.length <= 1024 &&
      /^[^/?#%[\]()\\\s]+$/.test(item.serverId) && typeof item.name === "string" &&
      /^[a-zA-Z0-9][a-zA-Z0-9_-]{0,63}$/.test(item.name)
    ) {
      const args = item.arguments ?? {};
      if (
        typeof args !== "object" || Array.isArray(args) || Object.keys(args).length > 64 ||
        Object.entries(args).some(([key, val]) => !key || typeof val !== "string")
      ) throw new Error("invalid_arguments");
      return Object.freeze({
        kind: "prompt",
        serverId: item.serverId,
        name: item.name,
        arguments: Object.freeze({ ...args }),
      });
    }
    if (
      item.kind === "object" && /^[a-f0-9]{64}$/.test(item.sha256) &&
      typeof item.mediaType === "string" && item.mediaType.length <= 256 &&
      /^[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*\/[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*$/.test(item.mediaType) &&
      typeof item.name === "string" && item.name.length <= 1024 && !/\p{Cc}/u.test(item.name)
    ) {
      return Object.freeze({
        kind: "object",
        sha256: item.sha256,
        mediaType: item.mediaType,
        name: item.name,
      });
    }
    throw new Error("invalid_context");
  });
  if (JSON.stringify(context).length + input.text.length > 64_000) {
    throw new Error("input_capacity");
  }
  return Object.freeze({ text: input.text, context: Object.freeze(context) });
}

export const isCommandInput = (text: string): boolean => /^\s*%/.test(text);

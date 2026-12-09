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

export const MaximumInputCharacters = 32_000;

/** A local submission rejection that the composer can display without losing its draft. */
export class InputCapacityError extends Error {
  readonly code = "input_capacity";
  constructor() {
    super("The input exceeds submission limits. Shorten the message or remove selected context.");
    this.name = "InputCapacityError";
  }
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
    typeof input.text !== "string" ||
    (input.context != null && (!Array.isArray(input.context) || input.context.length > 64))
  ) {
    throw new Error("invalid_input");
  }
  let characters = input.text.length;
  if (characters > MaximumInputCharacters) throw new InputCapacityError();
  const context = (input.context ?? []).map((item): InputContext => {
    if (!item || typeof item !== "object") throw new Error("invalid_context");
    if (
      item.kind === "skill" && typeof item.name === "string" &&
      /^[a-z0-9][a-z0-9-]{0,63}$/.test(item.name)
    ) {
      characters += item.name.length;
      if (characters > MaximumInputCharacters) throw new InputCapacityError();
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
      characters += item.serverId.length + item.name.length;
      for (const [key, val] of Object.entries(args)) {
        characters += key.length + (val as string).length;
      }
      if (characters > MaximumInputCharacters) throw new InputCapacityError();
      return Object.freeze({
        kind: "prompt",
        serverId: item.serverId,
        name: item.name,
        arguments: Object.freeze({ ...args }),
      });
    }
    if (
      item.kind === "object" && typeof item.sha256 === "string" &&
      /^[a-f0-9]{64}$/.test(item.sha256) &&
      typeof item.mediaType === "string" && item.mediaType.length <= 256 &&
      /^[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*\/[A-Za-z0-9][A-Za-z0-9!#$&^_.+-]*$/.test(item.mediaType) &&
      typeof item.name === "string" && item.name.length <= 1024 && !/\p{Cc}/u.test(item.name)
    ) {
      characters += item.sha256.length + item.mediaType.length + item.name.length;
      if (characters > MaximumInputCharacters) throw new InputCapacityError();
      return Object.freeze({
        kind: "object",
        sha256: item.sha256,
        mediaType: item.mediaType,
        name: item.name,
      });
    }
    throw new Error("invalid_context");
  });
  if (characters > MaximumInputCharacters) {
    throw new InputCapacityError();
  }
  return Object.freeze({ text: input.text, context: Object.freeze(context) });
}

/** Match the kernel's complete, case-insensitive command leader token. */
export function isCommandInput(text: string): boolean {
  // Unicode White_Space matches .NET char.IsWhiteSpace; JavaScript \s omits NEL and adds BOM.
  const leader = text.replace(/^\p{White_Space}+/u, "").split(/\p{White_Space}/u, 1)[0];
  return /^(?:%(?:mcp|model|permissions|plugin|session|status|workspace|maieutics)|\/(?:compact|mcp|model|permissions|plugin|session|status|workspace))$/i
    .test(leader);
}

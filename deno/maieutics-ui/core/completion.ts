import type {
  CommandCompletion,
  PluginAttachment,
  PromptChoice,
  SkillChoice,
} from "../../maieutics-frontend/frontendInput.ts";

export interface ComposerContextCatalog {
  readonly skills: readonly SkillChoice[];
  readonly prompts: readonly PromptChoice[];
}

export type CompletionTrigger =
  | {
    readonly kind: "command";
    readonly leader: "%" | "/";
    readonly tokenStart: number;
    readonly tokenEnd: number;
    readonly query: string;
    readonly includeContext: boolean;
  }
  | {
    readonly kind: "context";
    readonly leader: "$" | "@";
    readonly tokenStart: number;
    readonly tokenEnd: number;
    readonly query: string;
  };

export type ComposerSuggestion =
  | {
    readonly kind: "plugin";
    readonly key: string;
    readonly label: string;
    readonly serverId: string;
    readonly description: string;
    readonly attachment: PluginAttachment;
    readonly tokenStart: number;
    readonly tokenEnd: number;
  }
  | {
    readonly kind: "command";
    readonly key: string;
    readonly label: string;
    readonly text: string;
    readonly tokenStart: number;
    readonly tokenEnd: number;
  }
  | {
    readonly kind: "skill";
    readonly key: string;
    readonly label: string;
    readonly description: string;
    readonly skill: SkillChoice;
    readonly tokenStart: number;
    readonly tokenEnd: number;
  }
  | {
    readonly kind: "prompt";
    readonly key: string;
    readonly label: string;
    readonly serverId: string;
    readonly description: string;
    readonly prompt: PromptChoice;
    readonly tokenStart: number;
    readonly tokenEnd: number;
  };

const maxContextMatches = 32;

function trailingIdentifierLength(typed: string, after: string): number {
  return typed ? (/^[A-Za-z0-9_-]*/.exec(after)?.[0].length ?? 0) : 0;
}

/** Detect whether the caret sits inside a command (`%`/`/`) or inline context (`$`/`@`) token. */
export function detectCompletionTrigger(
  draft: string,
  caret: number,
): CompletionTrigger | undefined {
  if (caret < 0 || caret > draft.length) return undefined;
  const before = draft.slice(0, caret);
  const after = draft.slice(caret);

  const leadingCommand = /^(\s*)([%/])(.*)$/s.exec(before);
  if (leadingCommand) {
    const tokenStart = leadingCommand[1].length;
    const leader = leadingCommand[2] as "%" | "/";
    const rest = leadingCommand[3];
    const hasWhitespace = /\s/.test(rest);
    const trailingLength = !hasWhitespace ? trailingIdentifierLength(rest, after) : 0;
    return {
      kind: "command",
      leader,
      tokenStart,
      tokenEnd: caret + trailingLength,
      query: rest,
      includeContext: leader === "/" && !hasWhitespace,
    };
  }

  const inlineContext = /(?:^|[\s([{"'`])([$@])([^\s()[\]{}"'`,;。，：；！？]*)$/.exec(before);
  if (inlineContext) {
    const leader = inlineContext[1] as "$" | "@";
    const query = inlineContext[2];
    const tokenStart = caret - query.length - 1;
    const trailingLength = trailingIdentifierLength(query, after);
    return {
      kind: "context",
      leader,
      tokenStart,
      tokenEnd: caret + trailingLength,
      query,
    };
  }

  return undefined;
}

/** Rank and format context matches. Text after the caret can complete a known qualified prompt. */
export function matchContextSuggestions(
  catalog: ComposerContextCatalog,
  query: string,
  tokenStart: number,
  tokenEnd: number,
  textAfterCaret = "",
): ComposerSuggestion[] {
  const needle = query.trim().toLowerCase();
  const scored: { score: number; item: ComposerSuggestion }[] = [];

  for (const skill of catalog.skills) {
    const name = skill.name.toLowerCase();
    const description = skill.description.toLowerCase();
    let score = -1;
    if (!needle) score = 0;
    else if (name.startsWith(needle)) score = 0;
    else if (name.includes(needle)) score = 1;
    else if (description.includes(needle)) score = 2;
    if (score >= 0) {
      scored.push({
        score,
        item: {
          kind: "skill",
          key: `skill:${skill.name}`,
          label: skill.name,
          description: skill.description,
          skill,
          tokenStart,
          tokenEnd,
        },
      });
    }
  }

  for (const prompt of catalog.prompts) {
    if (!prompt.referencable) continue;
    const name = prompt.name.toLowerCase();
    const server = prompt.serverId.toLowerCase();
    const description = (prompt.description ?? "").toLowerCase();
    const identifier = `${prompt.serverId}/${prompt.name}`;
    const qualified = identifier.toLowerCase();
    let score = -1;
    if (!needle) score = 0;
    else if (name.startsWith(needle) || qualified.startsWith(needle)) score = 0;
    else if (name.includes(needle) || server.includes(needle)) score = 1;
    else if (description.includes(needle)) score = 2;
    if (score >= 0) {
      const continuation = identifier.slice(query.length);
      const qualifiedEnd = query && identifier.slice(0, query.length).toLowerCase() === needle &&
          textAfterCaret.slice(0, continuation.length).toLowerCase() ===
            continuation.toLowerCase() &&
          !/^[A-Za-z0-9_-]/.test(textAfterCaret.slice(continuation.length))
        ? tokenStart + 1 + identifier.length
        : tokenEnd;
      scored.push({
        score,
        item: {
          kind: "prompt",
          key: `prompt:${prompt.serverId}/${prompt.name}`,
          label: prompt.name,
          serverId: prompt.serverId,
          description: prompt.description ?? "",
          prompt,
          tokenStart,
          tokenEnd: Math.max(tokenEnd, qualifiedEnd),
        },
      });
    }
  }

  scored.sort((a, b) => a.score - b.score || a.item.label.localeCompare(b.item.label));
  return scored.slice(0, maxContextMatches).map((entry) => entry.item);
}

/** Combine validated server command matches with optional skill/prompt suggestions. */
export function mergeCompletionSuggestions(
  draftLength: number,
  commandAnswer: CommandCompletion | undefined,
  contextMatches: readonly ComposerSuggestion[],
): ComposerSuggestion[] {
  const result: ComposerSuggestion[] = [];
  if (
    commandAnswer &&
    commandAnswer.tokenStart >= 0 &&
    commandAnswer.tokenEnd >= commandAnswer.tokenStart &&
    commandAnswer.tokenEnd <= draftLength &&
    commandAnswer.matches.length <= 128
  ) {
    for (const attachment of commandAnswer.attachments?.slice(0, 32) ?? []) {
      result.push({
        kind: "plugin",
        key: "plugin:" + attachment.reference,
        label: attachment.name,
        serverId: attachment.provider,
        description: "",
        attachment,
        tokenStart: commandAnswer.tokenStart,
        tokenEnd: commandAnswer.tokenEnd,
      });
    }
    for (const text of commandAnswer.matches) {
      result.push({
        kind: "command",
        key: `command:${text}`,
        label: text,
        text,
        tokenStart: commandAnswer.tokenStart,
        tokenEnd: commandAnswer.tokenEnd,
      });
    }
  }
  result.push(...contextMatches);
  return result;
}

/** Remove an inline trigger token when inserting a structured context item, collapsing duplicate spaces. */
export function stripTriggerToken(
  draft: string,
  tokenStart: number,
  tokenEnd: number,
): { text: string; caret: number } {
  const before = draft.slice(0, tokenStart);
  const after = draft.slice(tokenEnd);
  if (before.endsWith(" ") && after.startsWith(" ")) {
    return { text: before + after.slice(1), caret: before.length };
  }
  return { text: before + after, caret: before.length };
}

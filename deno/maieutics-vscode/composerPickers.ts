/**
 * Picker discovery, opaque selection scoping and validation shared by the
 * anchored composer lists and the native QuickPick surfaces.
 */
import type { FrontendClient } from "./client.ts";
import type {
  ComposerPickerChoices,
  ComposerPickerKind,
  ComposerPickerOption,
} from "./actorProtocol.ts";
import type { InputContext, PromptChoice } from "../maieutics-frontend/frontendInput.ts";
import { readStructuredInput } from "../maieutics-frontend/frontendInput.ts";
import {
  formatModelProfileDisplay,
  resolveDefaultModelProfileLabel,
} from "../maieutics-frontend/frontendProtocol.ts";
import { FrontendError } from "./protocol.ts";

export type ProfileChoiceRecord = {
  readonly kind: "profile";
  readonly profileId: string | null;
};

export type ContextChoiceRecord =
  | { readonly kind: "file" }
  | { readonly kind: "skill"; readonly name: string }
  | { readonly kind: "prompt"; readonly prompt: PromptChoice };

export type PickerChoiceRecord = ProfileChoiceRecord | ContextChoiceRecord;

interface PendingChoice {
  readonly record: PickerChoiceRecord;
  readonly option: Omit<ComposerPickerOption, "token">;
}

interface PickerOperation {
  readonly id: string;
  readonly tokens: Map<string, PickerChoiceRecord>;
}

export class ComposerPickerRegistry {
  private readonly operations: Partial<Record<ComposerPickerKind, PickerOperation>> = {};

  constructor(private readonly nextToken: () => string = () => crypto.randomUUID()) {}

  invalidate(kind: ComposerPickerKind): void {
    delete this.operations[kind];
  }

  clear(): void {
    this.invalidate("profile");
    this.invalidate("context");
  }

  open(
    kind: ComposerPickerKind,
    pending: readonly PendingChoice[],
  ): { operationId: string; choices: ComposerPickerOption[] } {
    this.invalidate(kind);
    const operationId = this.nextToken();
    const tokens = new Map<string, PickerChoiceRecord>();
    const choices = pending.map(({ record, option }) => {
      let token = this.nextToken();
      while (tokens.has(token)) token = this.nextToken();
      tokens.set(token, record);
      return { ...option, token };
    });
    this.operations[kind] = { id: operationId, tokens };
    return { operationId, choices };
  }

  /** Tokens are bound to the current operation and retired on first use. */
  consume(
    kind: ComposerPickerKind,
    operationId: string,
    token: string,
  ): PickerChoiceRecord | undefined {
    if (typeof operationId !== "string" || typeof token !== "string") return undefined;
    const operation = this.operations[kind];
    if (!operation || operation.id !== operationId) return undefined;
    const record = operation.tokens.get(token);
    if (record === undefined) return undefined;
    operation.tokens.delete(token);
    return record;
  }
}

function errorMessage(error: unknown): string {
  const message = error instanceof Error && error.message
    ? error.message
    : "Could not load the available choices.";
  return message.slice(0, 512);
}

export async function loadProfileChoices(
  client: FrontendClient,
  sessionId: string,
  registry: ComposerPickerRegistry,
  signal: AbortSignal,
  onProfiles?: (profiles: Awaited<ReturnType<FrontendClient["profiles"]>>) => void,
): Promise<ComposerPickerChoices> {
  registry.invalidate("profile");
  try {
    const [profiles, current] = await Promise.all([
      client.profiles(signal, { discover: true }),
      client.sessionInfo(sessionId, signal),
    ]);
    signal.throwIfAborted();
    onProfiles?.(profiles);
    const defaultLabel = resolveDefaultModelProfileLabel(profiles, current.effectiveProfileId);
    const pending: PendingChoice[] = [
      {
        record: { kind: "profile", profileId: null },
        option: {
          kind: "profile",
          label: defaultLabel ? `Follow default · ${defaultLabel}` : "Follow default",
          current: current.overrideProfileId == null,
        },
      },
      ...profiles.map((profile): PendingChoice => {
        const display = formatModelProfileDisplay(profile);
        return {
          record: { kind: "profile", profileId: profile.id },
          option: {
            kind: "profile",
            label: display.label,
            description: display.detail,
            current: current.overrideProfileId != null &&
              current.overrideProfileId.toLowerCase() === profile.id.toLowerCase(),
          },
        };
      }),
    ];
    const currentOption = pending.find(({ option }) => option.current === true);
    const { operationId, choices } = registry.open("profile", pending);
    return {
      status: "ready",
      operationId,
      choices,
      ...(currentOption ? { currentLabel: currentOption.option.label } : {}),
    };
  } catch (error) {
    signal.throwIfAborted();
    return { status: "error", choices: [], message: errorMessage(error) };
  }
}

export async function loadContextChoices(
  client: FrontendClient,
  registry: ComposerPickerRegistry,
  signal: AbortSignal,
): Promise<ComposerPickerChoices> {
  registry.invalidate("context");
  try {
    const [skills, prompts] = await Promise.all([
      client.skills(signal),
      client.prompts(signal),
    ]);
    signal.throwIfAborted();
    const pending: PendingChoice[] = [
      {
        record: { kind: "file" },
        option: { kind: "file", label: "Select a file…" },
      },
      ...skills.skills.map((skill): PendingChoice => ({
        record: { kind: "skill", name: skill.name },
        option: {
          kind: "skill",
          label: skill.name,
          description: skill.description,
        },
      })),
      ...prompts.prompts.filter((prompt) => prompt.referencable).map((
        prompt,
      ): PendingChoice => ({
        record: { kind: "prompt", prompt },
        option: {
          kind: "prompt",
          label: prompt.name,
          description: prompt.serverId,
          detail: prompt.description,
        },
      })),
    ];
    const { operationId, choices } = registry.open("context", pending);
    return { status: "ready", operationId, choices };
  } catch (error) {
    signal.throwIfAborted();
    return { status: "error", choices: [], message: errorMessage(error) };
  }
}

export function validateContextChoice(value: InputContext): InputContext {
  try {
    const context = readStructuredInput({ text: "", context: [value] }).context?.[0];
    if (context !== undefined) return context;
  } catch {
    // Normalize every invalid shape to the same user-visible selection error.
  }
  throw new FrontendError(
    "invalid_request",
    400,
    "The selected context is no longer valid.",
  );
}

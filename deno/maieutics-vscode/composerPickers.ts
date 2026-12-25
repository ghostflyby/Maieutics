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
import messages from "./locales/en.json" with { type: "json" };
import { FrontendError } from "./protocol.ts";

export type PickerLocalizer = (message: string, ...values: readonly (string | number)[]) => string;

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
  private readonly generations: Record<ComposerPickerKind, number> = { profile: 0, context: 0 };
  private readonly operations: Partial<Record<ComposerPickerKind, PickerOperation>> = {};

  constructor(private readonly nextToken: () => string = () => crypto.randomUUID()) {}

  begin(kind: ComposerPickerKind): number {
    this.generations.profile++;
    this.generations.context++;
    delete this.operations.profile;
    delete this.operations.context;
    return this.generations[kind];
  }

  invalidate(kind: ComposerPickerKind): void {
    this.begin(kind);
  }

  clear(): void {
    this.generations.profile++;
    this.generations.context++;
    delete this.operations.profile;
    delete this.operations.context;
  }

  isCurrent(kind: ComposerPickerKind, generation: number): boolean {
    return this.generations[kind] === generation;
  }

  open(
    kind: ComposerPickerKind,
    generation: number,
    pending: readonly PendingChoice[],
  ): { operationId: string; choices: ComposerPickerOption[] } | undefined {
    if (!this.isCurrent(kind, generation)) return undefined;
    delete this.operations[kind];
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

export async function loadProfileChoices(
  client: FrontendClient,
  sessionId: string,
  registry: ComposerPickerRegistry,
  signal: AbortSignal,
  localize: PickerLocalizer,
  onProfiles?: (profiles: Awaited<ReturnType<FrontendClient["profiles"]>>) => void,
): Promise<ComposerPickerChoices> {
  const generation = registry.begin("profile");
  try {
    const [profiles, current] = await Promise.all([
      client.profiles(signal, { discover: true }),
      client.sessionInfo(sessionId, signal),
    ]);
    signal.throwIfAborted();
    const defaultLabel = resolveDefaultModelProfileLabel(profiles, current.effectiveProfileId);
    const pending: PendingChoice[] = [
      {
        record: { kind: "profile", profileId: null },
        option: {
          kind: "profile",
          label: defaultLabel
            ? localize(messages.followDefaultWith, defaultLabel)
            : localize(messages.followDefault),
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
    const opened = registry.open("profile", generation, pending);
    if (!opened) return { status: "stale", choices: [] };
    onProfiles?.(profiles);
    const { operationId, choices } = opened;
    return {
      status: "ready",
      operationId,
      choices,
      ...(currentOption ? { currentLabel: currentOption.option.label } : {}),
    };
  } catch (error) {
    signal.throwIfAborted();
    if (!registry.isCurrent("profile", generation)) return { status: "stale", choices: [] };
    return { status: "error", choices: [], message: errorMessage(error, localize) };
  }
}

export async function loadContextChoices(
  client: FrontendClient,
  registry: ComposerPickerRegistry,
  signal: AbortSignal,
  localize: PickerLocalizer,
  skillScope?: { sessionId?: string; workspaceRoot?: string },
): Promise<ComposerPickerChoices> {
  const generation = registry.begin("context");
  try {
    const [skills, prompts] = await Promise.all([
      client.skills(signal, skillScope),
      client.prompts(signal, skillScope),
    ]);
    signal.throwIfAborted();
    const pending: PendingChoice[] = [
      {
        record: { kind: "file" },
        option: { kind: "file", label: localize(messages.selectFile) },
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
    const opened = registry.open("context", generation, pending);
    if (!opened) return { status: "stale", choices: [] };
    const { operationId, choices } = opened;
    return { status: "ready", operationId, choices };
  } catch (error) {
    signal.throwIfAborted();
    if (!registry.isCurrent("context", generation)) return { status: "stale", choices: [] };
    return { status: "error", choices: [], message: errorMessage(error, localize) };
  }
}

function errorMessage(error: unknown, localize: PickerLocalizer): string {
  const message = error instanceof Error && error.message
    ? error.message
    : localize(messages.loadChoicesFailed);
  return message.slice(0, 512);
}

export async function discoverWithRetry(
  discover: () => Promise<ComposerPickerChoices | undefined>,
  askRetry: (message: string) => Promise<boolean>,
  signal: AbortSignal,
  localize: PickerLocalizer,
): Promise<ComposerPickerChoices | undefined> {
  while (true) {
    const result = await discover();
    if (!result || signal.aborted) return undefined;
    if (result.status !== "error") return result;
    const retry = await askRetry(result.message ?? localize(messages.loadChoicesFailed));
    if (!retry || signal.aborted) return undefined;
  }
}

export async function assertContextSkillAvailable(
  client: FrontendClient,
  name: string,
  signal: AbortSignal,
  localize: PickerLocalizer,
  skillScope?: { sessionId?: string; workspaceRoot?: string },
): Promise<void> {
  const { skills } = await client.skills(signal, skillScope);
  if (!skills.some((skill) => skill.name === name)) {
    throw new FrontendError("invalid_request", 400, localize(messages.contextGone));
  }
}

export async function refreshContextPrompt(
  client: FrontendClient,
  prompt: PromptChoice,
  signal: AbortSignal,
  localize: PickerLocalizer,
  promptScope?: { sessionId?: string; workspaceRoot?: string },
): Promise<PromptChoice> {
  const { prompts } = await client.prompts(signal, promptScope);
  const current = prompts.find((item) =>
    item.referencable && item.serverId === prompt.serverId && item.name === prompt.name
  );
  if (!current) {
    throw new FrontendError("invalid_request", 400, localize(messages.contextGone));
  }
  return current;
}

export function validateContextChoice(
  value: InputContext,
  localize: PickerLocalizer,
): InputContext {
  try {
    const context = readStructuredInput({ text: "", context: [value] }).context?.[0];
    if (context !== undefined) return context;
  } catch {
    // Normalize every invalid shape to the same user-visible selection error.
  }
  throw new FrontendError(
    "invalid_request",
    400,
    localize(messages.contextInvalid),
  );
}

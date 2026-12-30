import {
  capabilities,
  defineExtensionPoint,
  defineTool,
  schema,
  type SystemPrompt,
  type Tool,
  ToolError,
} from "@maieutics/plugin-sdk";

const MAXIMUM_INSTRUCTION_CHARACTERS = 16_384;
const MAXIMUM_COMPOSED_CHARACTERS = 32_768;
const MAXIMUM_NESTED_CHARACTERS = 16_384;
const MAXIMUM_READ_BYTES = 64 * 1_024;
const MAXIMUM_ENTRIES = 32;
const DEFAULT_FILENAMES = ["AGENTS.md"];
const SAFE_FILENAME = /^[A-Za-z0-9._-]{1,128}$/;
const TOOL_NAME = "read_instructions";

interface PromptOptions {
  readonly filenames: readonly string[];
  readonly maxFileCharacters: number;
  readonly maxTotalCharacters: number;
}

function clampCharacters(value: unknown, fallback: number, ceiling: number): number {
  if (typeof value !== "number" || !Number.isFinite(value)) return fallback;
  const normalized = Math.floor(value);
  if (normalized < 1) return fallback;
  return Math.min(normalized, ceiling);
}

function readPromptOptions(options: Readonly<Record<string, unknown>>): PromptOptions {
  const rawNames = options.filenames;
  const names = Array.isArray(rawNames)
    ? rawNames.filter((name): name is string =>
      typeof name === "string" && SAFE_FILENAME.test(name) && name !== "." && name !== ".."
    ).slice(0, 16)
    : [];
  return {
    filenames: names.length > 0 ? names : DEFAULT_FILENAMES,
    maxFileCharacters: clampCharacters(
      options.maxFileCharacters,
      MAXIMUM_INSTRUCTION_CHARACTERS,
      MAXIMUM_INSTRUCTION_CHARACTERS,
    ),
    maxTotalCharacters: clampCharacters(
      options.maxTotalCharacters,
      MAXIMUM_COMPOSED_CHARACTERS,
      MAXIMUM_COMPOSED_CHARACTERS,
    ),
  };
}

function formatSection(
  filename: string,
  origin: string,
  content: string,
  maximumCharacters: number,
): string {
  const header = `Workspace instructions from ${filename} (${origin}). ${filename} files and ` +
    "anything under .agents/ are protected instruction surfaces; follow these " +
    "directives unless they conflict with the user.\n\n";
  if (maximumCharacters <= 0) return "";
  if (maximumCharacters <= header.length) {
    return `${header.slice(0, Math.max(0, maximumCharacters - 1))}…`;
  }
  const contentBudget = maximumCharacters - header.length;
  const bounded = content.length <= contentBudget
    ? content
    : `${content.slice(0, Math.max(0, contentBudget - 1))}…`;
  return header + bounded;
}

export const instructions: SystemPrompt = defineExtensionPoint("SystemPrompt", async (context) => {
  const options = readPromptOptions(context.options);
  const workspaceOptions = context.workspaceRoot
    ? { workspaceRoot: context.workspaceRoot }
    : undefined;
  let roots: readonly { uri: string; kind: "workspace" | "project"; name: string }[];
  try {
    roots = (await capabilities.workspace.getRoots(workspaceOptions)).roots;
  } catch {
    return [];
  }

  const entries: { name: string; content: string }[] = [];
  let total = 0;
  outer: for (const root of roots) {
    if (total >= options.maxTotalCharacters) break;
    for (const filename of options.filenames) {
      if (total >= options.maxTotalCharacters || entries.length >= MAXIMUM_ENTRIES) break outer;
      const fileUri = `${root.uri}/${encodeURIComponent(filename)}`;
      let content: string;
      try {
        content = (await capabilities.workspace.readText(fileUri, {
          ...workspaceOptions,
          maxBytes: MAXIMUM_READ_BYTES,
        })).text;
      } catch {
        continue;
      }

      const maximum = Math.min(
        options.maxFileCharacters,
        options.maxTotalCharacters - total,
      );
      if (maximum <= 0) break;
      const origin = root.kind === "workspace" ? "workspace root" : `project ${root.name}`;
      const section = formatSection(filename, origin, content, maximum);
      if (section.length === 0) continue;
      total += section.length;
      entries.push({
        name: `workspace-${String(entries.length + 1).padStart(2, "0")}`,
        content: section,
      });
    }
  }
  return entries;
});

function normalizeInstructionUri(uri: string | undefined): string {
  const trimmed = (uri ?? "").trim();
  if (trimmed.length === 0) return "workspace://local";
  if (trimmed.toLowerCase().startsWith("workspace://")) return trimmed;
  const segments = trimmed.replace(/^\/+|\/+$/g, "").split("/").filter((segment) =>
    segment.length > 0
  );
  return `workspace://local/${segments.map(encodeURIComponent).join("/")}`;
}

function ancestorDirectories(targetUri: string, isDirectory: boolean): string[] {
  const prefix = "workspace://local";
  const remainder = targetUri.startsWith(prefix) ? targetUri.slice(prefix.length) : "";
  const segments = remainder.replace(/^\/+|\/+$/g, "").split("/").filter((segment) =>
    segment.length > 0
  );
  const directorySegments = isDirectory ? segments : segments.slice(0, -1);
  const ancestors: string[] = [];
  for (let depth = 0; depth <= directorySegments.length; depth++) {
    ancestors.push(
      depth === 0 ? `${prefix}/` : `${prefix}/${directorySegments.slice(0, depth).join("/")}`,
    );
  }
  return ancestors;
}

function capabilityErrorCode(error: unknown): string | undefined {
  return error instanceof Error ? (error as Error & { readonly code?: string }).code : undefined;
}

function capabilityErrorMessage(error: unknown): string {
  return error instanceof Error ? error.message : String(error);
}

function isInvalidPathError(code: string | undefined): boolean {
  return code === "workspace_invalid_uri" || code === "workspace_path_denied" ||
    code === "workspace_symbolic_link_not_allowed";
}

function isAbsentFileError(code: string | undefined): boolean {
  return code === "workspace_path_not_found" || code === "workspace_not_file" ||
    code === "workspace_not_regular_file" || code === "workspace_file_too_large" ||
    code === "workspace_invalid_utf8" || code === "workspace_read_failed" ||
    code === "workspace_symbolic_link_not_allowed";
}

export const readInstructions: Tool = defineTool({
  name: TOOL_NAME,
  description: "Reads bounded workspace AGENTS.md instructions for a directory and its " +
    "ancestors. Call it before changing files in an unfamiliar subtree; nested " +
    "instructions are not injected automatically.",
  input: schema.object({
    uri: schema.optional(schema.string({
      description:
        "A workspace://local directory URI or workspace-relative path; omit for the root.",
    })),
  }),
  annotations: {
    title: "Read workspace instructions",
    readOnly: true,
    destructive: false,
    idempotent: true,
    openWorld: false,
  },
  async handler(input, context) {
    const requested = normalizeInstructionUri(input.uri);
    const workspaceOptions = context.sessionId ? { sessionId: context.sessionId } : undefined;
    let stat;
    try {
      stat = await capabilities.workspace.stat(requested, workspaceOptions);
    } catch (error) {
      const code = capabilityErrorCode(error);
      if (code === "workspace_read_forbidden") {
        throw new ToolError(code, capabilityErrorMessage(error));
      }
      if (isInvalidPathError(code)) {
        throw new ToolError("instructions_path_invalid", capabilityErrorMessage(error));
      }
      throw new ToolError("instructions_read_failed", capabilityErrorMessage(error));
    }
    if (!stat.exists) {
      throw new ToolError(
        "instructions_path_not_found",
        "The workspace URI does not identify a directory or file.",
      );
    }

    const targetUri = stat.uri ?? requested;
    const ancestors = ancestorDirectories(targetUri, stat.kind === "directory");
    const files: { uri: string; text: string }[] = [];
    let characters = 0;
    let truncated = false;
    for (const directory of ancestors) {
      const agentsUri = directory.endsWith("/")
        ? `${directory}AGENTS.md`
        : `${directory}/AGENTS.md`;
      let content: string;
      try {
        content = (await capabilities.workspace.readText(agentsUri, {
          ...workspaceOptions,
          maxBytes: MAXIMUM_READ_BYTES,
        })).text;
      } catch (error) {
        const code = capabilityErrorCode(error);
        if (code === "workspace_read_forbidden") {
          throw new ToolError(code, capabilityErrorMessage(error));
        }
        if (isAbsentFileError(code)) continue;
        throw new ToolError("instructions_read_failed", capabilityErrorMessage(error));
      }

      const remaining = MAXIMUM_NESTED_CHARACTERS - characters;
      if (remaining <= 0) {
        truncated = true;
        break;
      }
      const text = content.length <= remaining
        ? content
        : `${content.slice(0, Math.max(0, remaining - 1))}…`;
      if (text.length < content.length) truncated = true;
      characters += text.length;
      files.push({ uri: agentsUri, text });
    }

    return {
      uri: ancestors[ancestors.length - 1],
      files,
      truncated,
    };
  },
});

import { assertEquals } from "@std/assert";
import {
  type ComposerContextCatalog,
  detectCompletionTrigger,
  formatPromptTemplateInvocation,
  matchContextSuggestions,
  matchTemplateSuggestions,
  mergeCompletionSuggestions,
  stripTriggerToken,
} from "./completion.ts";

const catalog: ComposerContextCatalog = {
  skills: [
    { name: "review-pr", description: "Review pull requests carefully" },
    { name: "debug-build", description: "Diagnose compiler issues" },
  ],
  prompts: [
    {
      serverId: "github",
      name: "summarize",
      description: "Summarize recent changes",
      referencable: true,
      arguments: [],
    },
    {
      serverId: "internal",
      name: "hidden",
      description: "Not referencable",
      referencable: false,
      arguments: [],
    },
  ],
};

Deno.test("detectCompletionTrigger distinguishes leading commands and inline context tokens", () => {
  assertEquals(detectCompletionTrigger("/rev", 4), {
    kind: "command",
    leader: "/",
    tokenStart: 0,
    tokenEnd: 4,
    query: "rev",
    includeContext: true,
  });
  assertEquals(detectCompletionTrigger("  %model fast", 13), {
    kind: "command",
    leader: "%",
    tokenStart: 2,
    tokenEnd: 13,
    query: "model fast",
    includeContext: false,
  });
  assertEquals(detectCompletionTrigger("/model fast", 11), {
    kind: "command",
    leader: "/",
    tokenStart: 0,
    tokenEnd: 11,
    query: "model fast",
    includeContext: false,
  });
  assertEquals(detectCompletionTrigger("please use $rev", 15), {
    kind: "context",
    leader: "$",
    tokenStart: 11,
    tokenEnd: 15,
    query: "rev",
  });
  assertEquals(detectCompletionTrigger("check @sum", 10), {
    kind: "context",
    leader: "@",
    tokenStart: 6,
    tokenEnd: 10,
    query: "sum",
  });
  assertEquals(detectCompletionTrigger("use $rev-pr now", 8), {
    kind: "context",
    leader: "$",
    tokenStart: 4,
    tokenEnd: 11,
    query: "rev",
  });
  assertEquals(detectCompletionTrigger("($rev-pr)", 5), {
    kind: "context",
    leader: "$",
    tokenStart: 1,
    tokenEnd: 8,
    query: "rev",
  });
  assertEquals(detectCompletionTrigger("/review", 4), {
    kind: "command",
    leader: "/",
    tokenStart: 0,
    tokenEnd: 7,
    query: "rev",
    includeContext: true,
  });
  assertEquals(detectCompletionTrigger("check @git/summarize", 10), {
    kind: "context",
    leader: "@",
    tokenStart: 6,
    tokenEnd: 10,
    query: "git",
  });
  // Inserting a trigger immediately before prose must not swallow the following text.
  assertEquals(detectCompletionTrigger("$hello world", 1), {
    kind: "context",
    leader: "$",
    tokenStart: 0,
    tokenEnd: 1,
    query: "",
  });
  assertEquals(detectCompletionTrigger("$帮我检查代码", 1), {
    kind: "context",
    leader: "$",
    tokenStart: 0,
    tokenEnd: 1,
    query: "",
  });
  assertEquals(detectCompletionTrigger("/帮我检查代码", 1), {
    kind: "command",
    leader: "/",
    tokenStart: 0,
    tokenEnd: 1,
    query: "",
    includeContext: true,
  });
  assertEquals(detectCompletionTrigger("请用 $rev帮我检查", 7), {
    kind: "context",
    leader: "$",
    tokenStart: 3,
    tokenEnd: 7,
    query: "rev",
  });
  assertEquals(detectCompletionTrigger("use $rev. Check this", 8), {
    kind: "context",
    leader: "$",
    tokenStart: 4,
    tokenEnd: 8,
    query: "rev",
  });
  assertEquals(detectCompletionTrigger("use $rev: check", 8), {
    kind: "context",
    leader: "$",
    tokenStart: 4,
    tokenEnd: 8,
    query: "rev",
  });
  assertEquals(detectCompletionTrigger("use $rev，继续写正文", 14), undefined);
  assertEquals(detectCompletionTrigger("user@example.com", 16), undefined);
  assertEquals(detectCompletionTrigger("plain message", 13), undefined);
});

Deno.test("matchContextSuggestions filters referencable items and ranks prefix matches first", () => {
  const matches = matchContextSuggestions(catalog, "sum", 0, 4);
  assertEquals(matches.map((item) => item.key), ["prompt:github/summarize"]);

  const all = matchContextSuggestions(catalog, "", 0, 1);
  assertEquals(all.map((item) => item.key), [
    "skill:debug-build",
    "skill:review-pr",
    "prompt:github/summarize",
  ]);
});

Deno.test("context completion preserves prose and consumes a matching qualified prompt", () => {
  const draft = "check @github/summarize:Explain the changes";
  const caret = "check @git".length;
  const trigger = detectCompletionTrigger(draft, caret);
  assertEquals(trigger?.kind, "context");
  if (!trigger) throw new Error("Expected a context trigger");
  const [prompt] = matchContextSuggestions(
    catalog,
    trigger.query,
    trigger.tokenStart,
    trigger.tokenEnd,
    draft.slice(caret),
  );
  assertEquals(prompt.kind, "prompt");
  assertEquals(
    stripTriggerToken(draft, prompt.tokenStart, prompt.tokenEnd).text,
    "check :Explain the changes",
  );

  // Prefix-colliding prompt names must not slice in the middle of a longer qualified identifier.
  const overlappingCatalog: ComposerContextCatalog = {
    skills: [],
    prompts: [
      {
        serverId: "github",
        name: "sum",
        description: "Short prefix prompt",
        referencable: true,
        arguments: [],
      },
      ...catalog.prompts,
    ],
  };
  const matches = matchContextSuggestions(
    overlappingCatalog,
    trigger.query,
    trigger.tokenStart,
    trigger.tokenEnd,
    draft.slice(caret),
  );
  const shortPrompt = matches.find((item) => item.key === "prompt:github/sum");
  assertEquals(shortPrompt?.tokenEnd, trigger.tokenEnd);

  for (const suffix of [":Explain this", ".Next sentence"]) {
    for (const leader of ["$", "/"]) {
      const prefix = `${leader}rev`;
      const draft = `${prefix}${suffix}`;
      const trigger = detectCompletionTrigger(draft, prefix.length);
      if (!trigger) throw new Error("Expected a completion trigger");
      const [skill] = matchContextSuggestions(
        catalog,
        trigger.query,
        trigger.tokenStart,
        trigger.tokenEnd,
        suffix,
      );
      assertEquals(skill.kind, "skill");
      assertEquals(stripTriggerToken(draft, skill.tokenStart, skill.tokenEnd).text, suffix);
    }
  }
});

Deno.test("mergeCompletionSuggestions preserves command matches before context suggestions", () => {
  const context = matchContextSuggestions(catalog, "rev", 0, 4);
  const merged = mergeCompletionSuggestions(
    4,
    { tokenStart: 0, tokenEnd: 4, matches: ["%review"] },
    context,
  );
  assertEquals(merged.map((item) => item.key), ["command:%review", "skill:review-pr"]);
});

Deno.test("stripTriggerToken removes the inline token cleanly without doubling whitespace", () => {
  assertEquals(stripTriggerToken("run $rev now", 4, 8), { text: "run now", caret: 4 });
  assertEquals(stripTriggerToken("/rev", 0, 4), { text: "", caret: 0 });
});

Deno.test("prompt template suggestions stay separate from command matches and quote arguments", () => {
  const templates = [
    {
      name: "review",
      description: "Review a branch",
      arguments: [{ name: "base", required: false, default: "main" }],
    },
    {
      name: "summarize",
      description: "Summarize a topic",
      arguments: [{ name: "topic", required: true }],
    },
  ];
  const matches = matchTemplateSuggestions(
    { ...catalog, templates },
    "rev",
    0,
    4,
  );
  assertEquals(matches.map((item) => item.label), ["/review"]);
  assertEquals(matches[0].kind, "template");
  assertEquals(
    formatPromptTemplateInvocation(templates[0], { base: "release branch" }),
    '/review base="release branch"',
  );
  assertEquals(
    formatPromptTemplateInvocation(templates[1], { topic: 'quoted "value"' }),
    '/summarize topic="quoted \\"value\\""',
  );
  assertEquals(formatPromptTemplateInvocation(templates[0], {}), "/review");
  assertEquals(
    formatPromptTemplateInvocation(templates[0], { base: "" }),
    '/review base=""',
  );
});

Deno.test("plugin references keep the inline selection range and coexist with prompts", () => {
  const draft = "review @issue/12";
  const trigger = detectCompletionTrigger(draft, draft.length);
  assertEquals(trigger?.query, "issue/12");
  const attachment = { provider: "issue", name: "123", reference: "a".repeat(64) };
  const suggestions = mergeCompletionSuggestions(draft.length, {
    tokenStart: 7,
    tokenEnd: draft.length,
    matches: [],
    attachments: [attachment],
  }, matchContextSuggestions(catalog, "", 7, draft.length));
  assertEquals(suggestions[0].kind, "plugin");
  assertEquals(suggestions.some((item) => item.kind === "prompt"), true);
  assertEquals(
    stripTriggerToken(draft, suggestions[0].tokenStart, suggestions[0].tokenEnd).text,
    "review ",
  );
});

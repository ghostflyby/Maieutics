import { BrowserScenarioFailure } from "../../test/browser_runner.ts";
export { BrowserScenarioFailure };
/** Portable evidence identifies input bytes, without claiming an unmeasured Git revision. */
export type SourceHashes = Readonly<Record<string, string>>;

export const scrollMutations = [
  {
    name: "elastic-overscroll-treated-as-history-movement",
    scenario: "bottom-following",
    mutation: {
      file: "vue/history.ts",
      before: "if (!fromApplication && !atEnd && Math.abs(scrollTop - lastScrollTop) > 1) {",
      after: "if (!fromApplication && Math.abs(element.scrollTop - lastScrollTop) > 1) {",
      expected_matches: 1,
    },
    assertion: "elastic overscroll at the live end disabled following",
  },
  {
    name: "boundary-wheel-disables-following",
    scenario: "bottom-following",
    mutation: {
      file: "vue/history.ts",
      before: "onWheel: () => {",
      after: "onWheel: () => { following.value = false;",
      expected_matches: 1,
    },
    assertion: "input without moving away from the live end exposed the latest-output button",
  },
  {
    name: "gesture-height-cache-not-restored",
    scenario: "short-scroll",
    mutation: {
      file: "vue/history.ts",
      before:
        "virtual.value.resizeItem(index, liveSizes.get(current.key) ?? layout.height(current));",
      after: "void index; void liveSizes; void layout; void current;",
      expected_matches: 1,
    },
    assertion: "gesture release jumped inside the long output",
  },
  {
    name: "scroll-idle-fallback-disabled",
    scenario: "short-scroll",
    mutation: {
      file: "vue/history.ts",
      before: "if (!scrolling && heldPointer === undefined && !heldMouse) finishScrollGesture();",
      after: "void scrolling;",
      expected_matches: 1,
    },
    assertion: "wheel scrolling never released frozen geometry without native scrollend",
  },
  {
    name: "following-scroll-disabled",
    scenario: "following",
    mutation: {
      file: "vue/history.ts",
      before: "if (following.value && viewport.value && !frozenLayout.value)",
      after: "if (false && following.value && viewport.value && !frozenLayout.value)",
      expected_matches: 1,
    },
    assertion: "following mode left a measured growing tail below the viewport",
  },
  {
    name: "anchor-write-omitted-acknowledgement-retained",
    scenario: "projection-anchor",
    mutation: {
      file: "vue/history.ts",
      before: "virtual.value.scrollToOffset(position[0] + inside);",
      after: "void position; // Mutation: retain acknowledgement but omit the anchor scroll write.",
      expected_matches: 1,
    },
    assertion: "non-frozen page replacement moved the history anchor",
  },
  {
    name: "unloaded-gesture-offset-zeroed",
    scenario: "unloaded-gesture",
    mutation: {
      file: "vue/history.ts",
      before: "offset: anchor.inside,",
      after: "offset: 0,",
      expected_matches: 1,
    },
    assertion: "unloaded gesture acknowledgement lost its pixel offset",
  },
  {
    name: "loaded-gesture-offset-zeroed",
    scenario: "loaded-gesture",
    mutation: {
      file: "vue/history.ts",
      before: "offset: anchor.inside,",
      after: 'offset: target.type === "entry" ? 0 : anchor.inside,',
      expected_matches: 1,
    },
    assertion: "loaded gesture acknowledgement lost its pixel offset",
  },
  {
    name: "projection-ordinal-zeroed",
    scenario: "projection-anchor",
    mutation: {
      file: "vue/history.ts",
      before: "ordinal: target.ordinal,",
      after: "ordinal: 0,",
      expected_matches: 1,
    },
    assertion: "projection acknowledgement lost its logical ordinal",
  },
  {
    name: "projection-offset-zeroed",
    scenario: "projection-anchor",
    mutation: {
      file: "vue/history.ts",
      before: "offset: inside",
      after: "offset: 0",
      expected_matches: 1,
    },
    assertion: "projection acknowledgement lost its pixel offset",
  },
  {
    name: "index-capacity-presented-as-generic-error",
    scenario: "range-diagnostics",
    mutation: {
      file: "localization.ts",
      before: 'return "indexCapacity";',
      after: 'return "readFailure";',
      expected_matches: 1,
    },
    assertion: "zero-progress page admission did not present index_capacity",
  },
  {
    name: "range-capacity-presented-as-index-capacity",
    scenario: "range-diagnostics",
    mutation: {
      file: "localization.ts",
      before: 'return "rangeCapacity";',
      after: 'return "indexCapacity";',
      expected_matches: 1,
    },
    assertion: "fragmented page admission did not present range_capacity",
  },
  {
    name: "waiting-range-cancel-label-replaced",
    scenario: "range-diagnostics",
    mutation: {
      file: "vue/history.ts",
      before: "props.localize(messages.cancelRetry)",
      after: "props.localize(messages.loadRange)",
      expected_matches: 1,
    },
    assertion: "waiting range must offer cancellation and retry",
  },
  {
    name: "post-composition-enter-guard-removed",
    scenario: "composer",
    mutation: {
      file: "vue/composer.ts",
      before: " && event.keyCode !== 229",
      after: "",
      expected_matches: 1,
    },
    assertion: "the shortcut cancelled WebKit's IME confirmation",
  },
] as const;

export type ScrollMutationCase = typeof scrollMutations[number];

export interface ScrollMutation {
  readonly file: "localization.ts" | "vue/history.ts" | "vue/composer.ts";
  readonly before: string;
  readonly after: string;
  readonly expected_matches: number;
}

/** Recorded negative and restored browser verdicts for the hashed inputs. */
export interface ScrollEvidence {
  readonly schema_version: 3;
  readonly source: { readonly kind: "worktree-snapshot"; readonly files_sha256: SourceHashes };
  readonly command: "deno task check:evidence";
  readonly cases: readonly {
    readonly name: string;
    readonly mutation: {
      readonly file: string;
      readonly before: string;
      readonly after: string;
      readonly expected_matches: number;
    };
    readonly outcome: "failed";
    readonly assertion: string;
  }[];
  readonly restored: {
    readonly outcome: "passed";
    readonly scenario_count: number;
    readonly scenarios: readonly string[];
  };
}

function require(condition: unknown, explanation: string): asserts condition {
  if (!condition) throw new Error(`UI regression evidence: ${explanation}`);
}
function object(value: unknown, keys: readonly string[]): Record<string, unknown> {
  require(typeof value === "object" && value !== null && !Array.isArray(value), "invalid record");
  const record = value as Record<string, unknown>;
  require(
    Object.keys(record).length === keys.length && keys.every((key) => Object.hasOwn(record, key)),
    "unexpected fields; record a worktree snapshot without Git or environment metadata",
  );
  return record;
}

/** Reject stale, incomplete or non-portable evidence before running the browser job. */
export function verifyEvidence(value: unknown, current: SourceHashes): void {
  const record = object(value, ["schema_version", "source", "command", "cases", "restored"]);
  require(
    record.schema_version === 3 && record.command === "deno task check:evidence",
    "unsupported schema or command",
  );
  const source = object(record.source, ["kind", "files_sha256"]);
  require(source.kind === "worktree-snapshot", "source must identify the measured working tree");
  require(
    typeof source.files_sha256 === "object" && source.files_sha256 !== null &&
      !Array.isArray(source.files_sha256),
    "missing source hashes",
  );
  const hashes = source.files_sha256 as Record<string, unknown>;
  const names = Object.keys(current);
  require(
    names.length > 0 && names.length === Object.keys(hashes).length &&
      names.every((name) => Object.hasOwn(hashes, name)),
    "source inventory changed; rerun all mutations and the restored suite",
  );
  for (const name of names) {
    require(
      typeof hashes[name] === "string" && /^[a-f0-9]{64}$/.test(hashes[name]),
      `invalid hash for ${name}`,
    );
    require(
      hashes[name] === current[name],
      `stale source ${name}; rerun all mutations and the restored suite`,
    );
  }
  require(
    Array.isArray(record.cases) && record.cases.length === scrollMutations.length,
    "missing mutation results",
  );
  for (const [index, expected] of scrollMutations.entries()) {
    const result = object(record.cases[index], ["name", "mutation", "outcome", "assertion"]);
    require(
      result.name === expected.name && result.outcome === "failed" &&
        result.assertion === expected.assertion,
      "mutation must fail at its intended assertion, without environment-dependent logs",
    );
    const mutation = object(result.mutation, ["file", "before", "after", "expected_matches"]);
    for (const key of ["file", "before", "after", "expected_matches"] as const) {
      require(
        mutation[key] === expected.mutation[key],
        `mutation definition changed: ${expected.name}`,
      );
    }
  }
  const restored = object(record.restored, ["outcome", "scenario_count", "scenarios"]);
  require(
    restored.outcome === "passed" && typeof restored.scenario_count === "number" &&
      Number.isSafeInteger(restored.scenario_count) && restored.scenario_count > 0 &&
      Array.isArray(restored.scenarios) && restored.scenarios.length === restored.scenario_count &&
      restored.scenarios.every((name) => typeof name === "string" && name.length > 0) &&
      new Set(restored.scenarios).size === restored.scenarios.length,
    "restored suite did not pass",
  );
}

/** Enumerate source/test inputs so additions and deletions also invalidate recorded evidence. */
export async function sourceHashes(root: URL): Promise<SourceHashes> {
  const files: { name: string; url: URL }[] = [];
  const walk = async (directory: URL, prefix: string): Promise<void> => {
    for await (const entry of Deno.readDir(directory)) {
      const name = prefix + entry.name;
      if (
        name === ".git" || name === "dist" || name === "node_modules" ||
        name === "test/evidence" || entry.name === ".DS_Store"
      ) continue;
      require(!entry.isSymlink, `symbolic inputs are unsupported: ${name}`);
      const url = new URL(
        encodeURIComponent(entry.name) + (entry.isDirectory ? "/" : ""),
        directory,
      );
      if (entry.isDirectory) await walk(url, `${name}/`);
      else if (entry.isFile) files.push({ name, url });
    }
  };
  await walk(root, "");
  for (const name of ["../deno.json", "../deno.lock", "../test/browser_runner.ts"]) {
    files.push({ name, url: new URL(name, root) });
  }
  const hashes = await Promise.all(
    files.sort((a, b) => a.name.localeCompare(b.name, "en")).map(async ({ name, url }) => {
      const bytes = await Deno.readFile(url);
      const digest = new Uint8Array(await crypto.subtle.digest("SHA-256", bytes));
      return [
        name,
        [...digest].map((byte) => byte.toString(16).padStart(2, "0")).join(""),
      ] as const;
    }),
  );
  return Object.fromEntries(hashes);
}

/** Apply exactly the intended single mutation; missing/duplicate matches cannot count as evidence. */
export function applyMutation(source: string, mutation: ScrollMutation): string {
  require(
    mutation.before.length > 0 && mutation.expected_matches === 1 &&
      source.split(mutation.before).length - 1 === mutation.expected_matches,
    "mutation no longer matches once",
  );
  return source.replace(mutation.before, () => mutation.after);
}

/** Execute each negative case and a restored suite; static JSON claims cannot satisfy this gate. */
export async function observeEvidence(
  files: SourceHashes,
  run: (mutation?: ScrollMutationCase) => Promise<string[]>,
): Promise<ScrollEvidence> {
  const cases: ScrollEvidence["cases"][number][] = [];
  for (const expected of scrollMutations) {
    let failure: unknown;
    try {
      await run(expected);
    } catch (error) {
      failure = error;
    }
    require(failure !== undefined, `mutant survived: ${expected.name}`);
    if (
      !(failure instanceof BrowserScenarioFailure && failure.message.includes(expected.assertion))
    ) {
      throw new Error(
        `UI regression evidence: mutant failed at an unexpected assertion: ${expected.name}`,
        { cause: failure },
      );
    }
    const { name, mutation, assertion } = expected;
    cases.push({ name, mutation, assertion, outcome: "failed" });
  }
  const scenarios = await run();
  const result: ScrollEvidence = {
    schema_version: 3,
    source: { kind: "worktree-snapshot", files_sha256: files },
    command: "deno task check:evidence",
    cases,
    restored: { outcome: "passed", scenario_count: scenarios.length, scenarios },
  };
  verifyEvidence(result, files);
  return result;
}

/** Compare the recorded successful scenarios with today's executed browser result, including names. */
export function verifyObservedEvidence(record: unknown, observed: ScrollEvidence): void {
  verifyEvidence(record, observed.source.files_sha256);
  const restored = object(
    object(record, ["schema_version", "source", "command", "cases", "restored"]).restored,
    ["outcome", "scenario_count", "scenarios"],
  );
  require(
    restored.scenario_count === observed.restored.scenario_count &&
      JSON.stringify(restored.scenarios) === JSON.stringify(observed.restored.scenarios),
    "recorded scenarios differ from the executed restored suite",
  );
}

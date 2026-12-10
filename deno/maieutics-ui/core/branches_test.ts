import { assertEquals } from "@std/assert";
import { branchNeighbors } from "../core/branches.ts";
import type {
  BranchNavigation,
  BranchSibling,
} from "../../maieutics-frontend/frontendConversation.ts";

const options: BranchSibling[] = [
  { sessionId: "a".repeat(32), title: "Root", current: true },
  { sessionId: "b".repeat(32), title: "Fork one", current: false },
  { sessionId: "c".repeat(32), title: "Fork two", current: false },
];

const navigation = (position: number, total = options.length): BranchNavigation => ({
  position,
  total,
  options,
});

Deno.test("the first sibling has no previous branch and points at the next", () => {
  assertEquals(branchNeighbors(undefined), {});
  assertEquals(branchNeighbors(navigation(1)), {
    next: options[1],
  });
});

Deno.test("a middle sibling points both ways", () => {
  assertEquals(branchNeighbors(navigation(2)), {
    previous: options[0],
    next: options[2],
  });
});

Deno.test("the last sibling disables the forward step rather than wrapping", () => {
  assertEquals(branchNeighbors(navigation(3)), {
    previous: options[1],
  });
});

Deno.test("a single-branch position has no neighbors and out-of-range positions resolve none", () => {
  assertEquals(branchNeighbors(navigation(1, 1)), {});
  assertEquals(branchNeighbors(navigation(0)), {});
  assertEquals(branchNeighbors(navigation(4)), {});
});

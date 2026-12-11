import type {
  BranchNavigation,
  BranchSibling,
} from "../../maieutics-frontend/frontendConversation.ts";

/** The sibling immediately before and after the addressed branch. */
export interface BranchNeighbors {
  readonly previous?: BranchSibling;
  readonly next?: BranchSibling;
}

/** Resolves the inline `< 1 / N >` neighbors without wrapping: the first and last
 * branch disable the step in that direction. Absent or unbranched navigation has none. */
export function branchNeighbors(navigation: BranchNavigation | undefined): BranchNeighbors {
  if (!navigation || navigation.total < 2) return {};
  const index = navigation.position - 1;
  if (index < 0 || index >= navigation.options.length) return {};
  return {
    ...(index > 0 ? { previous: navigation.options[index - 1] } : {}),
    ...(index + 1 < navigation.options.length ? { next: navigation.options[index + 1] } : {}),
  };
}

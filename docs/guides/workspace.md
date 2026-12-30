---
title: Workspace resources
description: Resolve workspace mounts, object references and task URIs before reading or editing files.
maieutics:
  skill: maieutics-workspace
  appliesTo:
    tools: ["read_text"]
---

# Workspace resources

Use `workspace://local/` for the active workspace. A mounted project named
`demo` exposes its README at `workspace://local/projects/demo/README.md`.
Use returned URIs and preserve escaping. Check the active workspace after
a mount changes. Read the relevant file and the nearest applicable
`AGENTS.md` before editing.

- Use `read_text` for text resources. Follow returned offsets for long files.
- `objects://{sha256}` reads immutable JSON by its 64-character lowercase
  content digest. Reuse the exact address from the tool result.
- A `task://` URI identifies a task. Use the returned reference to inspect
  status and results. A running task can still produce more output.
- `skill://{name}` reads a guide selected by the active skill catalog, and
  `skill://{name}/{path}` reads a companion file confined inside that skill's
  directory (or a linked built-in guide).
- For editor-only resources, use `ide_fs_list` and pass the returned
  `idefs://` addresses directly to `ide_fs_read` or `ide_fs_search`.

Restricted metadata directories (`.maieutics` and `.git`) are excluded from
`list_directory` and `search_text`, and direct workspace tool access to them is
denied with `workspace_path_denied`.

Workspace instructions have write protection. Present the intended change to
`AGENTS.md` for approval. Keep the original path and honor a denial, including
when a shell or another tool could also access the file.

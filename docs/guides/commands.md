---
title: Management commands
description: Guide users through model, session, plugin, permission, workspace and MCP commands.
maieutics:
  skill: maieutics-commands
  appliesTo:
    outputTargets: ["Human"]
---

# Management commands

Enter a command in its own composer cell. Use completion to select identifiers
and arguments. Treat changes to the active session, model and approvals as
user decisions.

| Goal | Commands |
| --- | --- |
| Inspect the current environment | `%status` |
| Inspect prompt contributors and the latest composition | `%prompts` |
| Inspect models | `%model current`, `%model list`, `%model available` |
| Select a session model or return to the default | `%model use`, `%model reset` |
| Manage ChatGPT subscription sign-in | `%auth status`, `%auth login chatgpt`, `%auth logout chatgpt` |
| Review declarations and change plugin approval | `%plugin list`, `%plugin approve`, `%plugin revoke` |
| Examine or change permission rules | `%permissions current`, `%permissions allow`, `%permissions deny`, `%permissions clear` |
| Inspect or change the workspace | `%workspace current`, `%workspace open`, `%workspace close` |
| Find or resume a conversation | `%session current`, `%session list`, `%session resume` |
| Start, name or branch a conversation | `%session new`, `%session rename`, `%session fork` |
| Compact the active context | `/compact` or `%session compact` |
| List MCP servers | `%mcp list` |

Check the current selection before switching. Explain the effect of a
permission or plugin change before the user confirms it. Keep secrets out of
command cells.

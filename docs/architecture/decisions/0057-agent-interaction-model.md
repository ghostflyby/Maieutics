# ADR 0057: Agent Interaction Model, Schema Requests, and Media-Aware Prompts

Status: Draft (design; implementation pending)

Date: 2026-11-30

Amends: ADR 0028 (the generic wait may return a bounded source-defined data object),
ADR 0029 (elicitation becomes one producer of the request plane), ADR 0030
(decisions 2, 4, 5, 6, 7, 8, and 9 are amended; requests are not task state; child prompt
inheritance supersedes prompt replacement), ADR 0031 (detached children receive an explicit
profile), ADR 0038 (historical form framework; superseded by ADR 0050), ADR 0039 (child
skill-catalog inheritance), ADR 0044 (the approval gate is a request-plane producer), ADR 0045
(process-execution approval joins the request plane), ADR 0049 (child prompt replacement
is superseded; contribution applicability and budgets are added), ADR 0050 (the live form
contract becomes the human adapter)

Related: ADR 0032 (content provenance), ADR 0037 (declaration approval), ADR 0041 (MCP prompt
references), ADR 0054 (notebook form transport), ADR 0056 (Actor reactive refs)

## Context

Presentation, decision authority, and prompt composition are conflated today:

- Tool approval already routes a child's approval request to the parent session's human
  stream, but an agent decision maker has no surface for it, and MCP elicitation in a child
  run is still declined (ADR 0030). What is missing is a decision channel, not every child
  decision surface.
- A form is implemented as a display family, so its data contract cannot be answered by a
  model. The same request should be a form to a human and schema data to an agent.
- Presentation format (Markdown, Vue) and consumable media (images, structured data) are
  different capabilities, but no interaction profile states who consumes a run's output:
  frontend capabilities carry rendering versions, not per-run media. A vision-capable agent
  can use an image that a text-only consumer cannot, and some tasks genuinely require it.
- Child runs lose the configured base prompt because `spec.Instructions` replaces
  `SystemPrompt`, and lose the additional instructions because `SystemInstructions` is
  cleared, even when the child has the tools those instructions describe.
- Unattended operation is implicit in the absence of a frontend rather than an explicit
  profile. An unattended run is still the decision maker for its own children.

## Decision

1. **One interaction profile per run, with separate self and child roles.**
   `InteractionProfile` describes who consumes this run's output and who answers this run's
   requests. It is captured with the run's profile lease and applies to the whole model/tool
   loop. A session-level switch applies to the next run only; an active run keeps its captured
   profile.

   | Field | Values | Meaning |
   |---|---|---|
   | `DecisionMaker` | `None`, `Human`, `Agent` | Who answers this run's requests. `Agent` is the owning parent run; it is valid only for a child. A top-level run is `Human` or `None`. |
   | `Requests` | `None`, `Schema` | Whether this run's decision maker can answer bounded `{id, schema}` requests. |
   | `OutputMedia` | set containing `Text`, plus `Image`, `Structured` | Media the consumer of this run's output can consume. |

   `Text` is always present; `Requests = Schema` requires a decision maker. `OutputMedia`
   containing `Structured` is valid for machine consumers, and `Image` requires a declared
   image-input capability on that consumer.

   The decision-maker role for children is separate from the run's own profile: any run whose
   `Subagents` options allow children registers `answer_request` and `list_requests`
   regardless of its own `DecisionMaker`. The requester tool registers only when the run's own
   `Requests = Schema`.

   Valid profiles: a top-level run is `Human` or `None`; a child is `Agent` by default, or
   `Human` with an explicit human-session recipient; a detached child is `None`. A child may
   not be `None` while it has an owning parent run.

   The profile is session state selected by configuration or an explicit session setting, not
   by connection presence. A human frontend is "rich" only when its events-upgrade `media`
   announcement includes `Image`; without an announcement the session is plain text. Multiple
   connections share the session-selected media, and a late connection changes only the next
   run. Defaults: a rich human session is `Human/Schema/{Text, Image}`; a plain text session
   is `Human/Schema/{Text}`; unattended automation is `None/None/{Text, Structured}`; a child
   is `Agent/Schema/` + the parent model's declared input media; a detached child is
   `None/None/{Text, Structured}`. The parent run is the consumer of the child's report; a
   rich human display sink does not grant the child more media.

2. **The request plane is a dedicated channel, not task state.** A request record is
   `{id, prompt, schema, requesterRunId, requesterSessionId, recipient, sourceTaskUri?}`,
   where `recipient` is `{kind: "session" | "run", id}`, owned by a request registry with its
   own delivery, retention, and answer path. Request content never enters a task snapshot and
   is never returned by `task_wait`; `sourceTaskUri` identifies the originating task, so the
   task URI is provenance, not transport. The id carries an owner prefix: `request-` for the
   generic plane, `approve-` for human tool approval, `elicit-` for human elicitation; an
   agent-decided approval or elicitation is a single generic `request-` record, not a second
   frame.

   The schema is untrusted — primitive kinds, bounded depth/size, no component code, and no
   request content in logs. While pending, the record lives only in the request registry,
   bounded by per-requester, per-recipient, and process-wide caps, a retention window, and
   `RequestTimeout` (default 120 s). The outcome is terminal (`accept`, `decline`, `cancel`);
   values ride only with `accept` and are validated against the schema. Approval and
   elicitation keep their existing bounded waits; `RequestTimeout` is the generic-request
   default.

   **Only the recipient may answer.** The recipient is the human session selected by the
   presentation flow for a top-level run, or the owning parent run for a child; an explicit
   Human child uses an identified human session. A `None`/detached run has no recipient, so
   its requests are cancelled before delivery. `list_requests` returns only requests
   addressed to the calling run; `answer_request` and the human answer endpoint reject any
   other caller with a typed `not_recipient` error and leave the request pending.

   `Requests = None` gates every producer for that run's own requests, independent of
   `DecisionMaker`: `request_input` is not registered, approval and process approval deny, and
   MCP elicitation cancels with no recipient. It does not remove the run's ability to answer
   requests addressed to it as a child's decision maker.

   | Cause | Outcome |
   |---|---|
   | unauthorized answer | typed `not_recipient`; request stays pending |
   | routing failure, timeout, cancellation, budget | `cancel` |
   | decision maker refuses or returns an invalid value | `decline` (typed) |
   | tool-approval gate receives no affirmative answer | deny (gate decision, not a plane outcome) |

   A late answer to a settled request is idempotent or returns `request_not_pending`; a wake
   whose request ids are no longer pending is a stale signal and is ignored.

3. **All task blocking waits share one contract.** A blocking spawn, `task_wait`, and any
   future task wait complete on the awaited settlement, a request addressed to the waiting
   run (from any source task), a host callback, or timeout/cancellation. The result is
   `{outcome: settled | woken | timed-out | cancelled, taskUri?, data?}`; `data` is a bounded,
   versioned, source-defined, wait-only object, never a snapshot field and never visible
   through `task://`. The request plane sets a non-identifying request-pending marker in
   `data`; request bodies and ids come from `list_requests`, never from the wait result.
   Settlement wins when it and a request wake coincide; pending requests remain in the
   registry. The wake is recipient-scoped: any request addressed to the waiting run,
   regardless of which child produced it. The waiter answers and re-enters `task_wait`. One
   timeout/cancellation budget applies. Decision waits (approval, elicitation, and
   `request_input`) are single-request waits: they share the timeout, cancellation,
   authorization, and terminal-outcome rules, but they do not accept nested request
   interrupts; other requests remain in the registry.

4. **Human and agent adapters answer the same request.**

   - **Requester:** a run with `Requests = Schema` registers `request_input {prompt,
     schema, timeout?}`. It creates a generic `request-` record addressed to the run's
     decision maker and returns the terminal outcome; creation is bounded by the request
     plane's caps.
   - **Human adapter:** the frontend renders the schema as a form through the existing input
     loop. `input.request` gains an additive generic `request` kind; every frame carries its
     explicit kind. Id prefixes and dispatch: `input-` for REPL stdin, `elicit-` for
     elicitation, `approve-` for human tool approval, `request-` for the generic plane. The
     answer endpoint is session-scoped
     (`POST /v1/agent/sessions/{sessionId}/inputs/{requestId}`) and accepts only the recipient
     session; answers carry a JSON object in the existing string `value`, validated against
     the schema. The adapter may also publish a `maieutics/form` model, but the input frame
     remains canonical.
   - **Agent adapter:** `list_requests` returns only requests addressed to the calling run,
     in creation order, cursor-paginated over the bounded pending set; `answer_request
     {requestId, action, value}` answers only those and rejects any other caller with
     `not_recipient`. Request records appear in no task snapshot and in no `task_wait` result.
   - Answering is pull-only; the request-plane wake in decision 3 returns control. Rich
     components are never required — an agent decision maker sees only schema and values.

5. **Presentation format is a sink contract; media is a consumer capability.** Markdown/Vue
   output instructions stay unconditional in every prompt, including child and unattended
   runs; the model is not told whether or how a particular run is rendered. `OutputMedia`
   describes what the consumer of the run's output can read: `Text` is mandatory,
   `Structured` is for machine consumers (including agent tool results), and `Image` requires
   a declared image-input capability. A child defaults to `{Text, Structured}`, plus `Image`
   when the parent model declares image input; for an agent decision maker, input media comes
   from the model profile's declared input capabilities (for example an `ImageInput` model
   capability). Undeclared input media defaults to text only. Human media comes from a
   client-to-server announcement on the events upgrade (for example `media=text,image`) with
   a session-level override; absence defaults to text.

   Media that a consumer cannot read is referenced as a `workspace://` or `task://` URL.
   When the consumer can read it, binary media crosses the Agent boundary as native content
   (image content) in a bounded attachment list, never as base64, text, or JSON (invariants 14
   and 26); structured data remains JSON. Native attachments are materialized only for the
   current provider request; canonical history stores the object reference and media metadata,
   never the bytes, so history and `MaxToolResultBytes` limits are unchanged. This amends
   ADR 0030 decision 9(c): the URL remains the fallback, not the only representation for a
   media-capable consumer.

6. **Child prompts are inherited by the child's actual surface.** The configured base prompt
   is inherited. `spec.Instructions` is appended as a separate system message and never
   replaces the base; the spawn tool contract and `AgentSubagentSpec` docs change accordingly
   (the child can ask questions and does not receive a wholesale prompt replacement). The
   skill catalog is inherited only when the child's final tool set contains `read_text`, the
   tool that resolves `skill://`. Output rendering instructions are always inherited.
   Capability-specific prompts follow the tool families actually attached.

   The composer resolves the child's final tool set and hosted capabilities first, then
   applies prompt sections; `OptionsOverrideProfileProvider` (or its successor) composes
   applicability after tools resolve instead of replacing a pre-decorated profile. One
   `MaxInstructionCharacters` budget (default 65,536) covers the base, the appended task
   message, and all inherited sections; overflow fails acquisition rather than truncating.
   A detached child inherits the session base, output instructions, `read_text`-gated skills,
   capability prompts matching its own surface, and static `appliesTo` sections matching its
   own surface. It has no parent task message and no parent-specific sections.

   Plugin `SystemPrompt` contributions without declared applicability are unconditional.
   Static contributions may declare `appliesTo` as
   `{"tools": [...], "mcp": [...], "extensions": [...]}`; every declared category must match
   the child surface and at least one value within a category must match. Values are exact,
   case-sensitive tool names, MCP server ids, or extension-point catalog names; unknown
   categories or empty lists reject the declaration. Applicability joins the declaration
   fingerprint (invariant 28). Worker-provided results carry only
   `{name, content}` and remain unconditional until a declaration-level applicability surface
   is defined. MCP prompts remain user references (ADR 0041), not inherited system
   instructions.

7. **Unattended runs are a profile, not a prompt branch.** `None/None/...` gates approval and
   elicitation tooling and suppresses interactive surfaces; it does not change the prompt
   format contract. It still registers answer/discovery tools when it can have children: a
   child of an unattended run has `DecisionMaker = Agent`, and the parent answers through the
   agent adapter with no rich components. A detached child has no parent and therefore
   `None/None/{Text, Structured}`; it cannot request decisions.

## Compatibility and amendments

- Frontend wire changes are proposed, not implemented: one generic `request` kind, the
  `request-`/`elicit-`/`approve-`/`input-` id prefixes and their dispatch arms, the
  JSON-object answer encoding, recipient-only answer checks on a session-scoped endpoint
  (`POST /v1/agent/sessions/{sessionId}/inputs/{requestId}`), and the events-upgrade `media`
  announcement. Existing elicitation and approval requests and answers keep their meaning.
  The requester/answer/discovery tools are model-facing and do not cross the wire.
- ADR 0028: request records are not task state. The generic wait may return a bounded,
  source-defined, wait-only `data` object; it is not a snapshot field and is not visible
  through `task://`. The task status vocabulary is unchanged. The task URI remains the
  request's source identity.
- ADR 0029: elicitation becomes one producer of the request plane. Attribution identifies the
  requesting run and its decision maker; a Human decision maker gets the `elicit-` form, an
  Agent decision maker gets a generic `request-` record addressed to the parent run (not a
  duplicate frame), and a `None`/detached run or `Requests = None` cancels. Routing failure,
  timeout, and cancellation map to `cancel`; a capable refusal maps to `decline`.
- ADR 0030: decisions 2, 4, 5, 6, 7, 8, and 9 are amended. Decision 2 gains the constrained
  schema request/response channel, carried by the dedicated request plane rather than the
  task plane, with constrained identity and recipient routing but no general addressing or
  cross-run event ordering; decisions 4 and 5 keep requests out of task state; decisions 6
  and 7 use the same unified wait contract for blocking spawn and `task_wait`; decision 8
  adds the requester/answer/discovery tools and request registry to the model-visible
  boundaries; decision 9's exclusion is narrowed to rich human interaction and admits native
  media for a media-capable consumer. The prohibition on a general or lateral agent-to-agent
  channel is unchanged.
- ADR 0031: detached children have no owning parent run and use the `None/None` profile.
- ADR 0039: the child skill-catalog rule replaces the wholesale prompt replacement.
- ADR 0044: the tool-approval gate becomes a request-plane producer. A Human decision maker
  keeps the `approve-` frame and session-scoped `always`; an Agent decision maker gets a
  single generic `request-` record answered single-use through `answer_request` (no
  `always`); `None` or `Requests = None` auto-denies approval-required tools rather than
  omitting them. Only the recipient may answer; a non-recipient gets `not_recipient` and the
  request stays pending. The existing `tool.approval_requested/resolved` events remain; an
  agent-decided request has exactly one surface. A non-affirmative approval decision or
  approval timeout is a gate `deny`, not a plane outcome.
- ADR 0045: process-execution approval becomes a request-plane producer with the same
  decision routing, recipient check, and `Requests = None` denial; it does not stay
  human-only.
- ADR 0049: child prompt replacement is superseded by decision 6; the `MaxInstructionCharacters`
  budget and static `appliesTo` matching are added to its contract.
- ADR 0038 is historical; the live form contract is ADR 0050, with ADR 0054 carrying the
  Actor transport. The form data contract is the human adapter of the request plane; the
  renderer, transport, and snapshot behavior are unchanged. These amendments are proposed,
  not implemented.

## Consequences

- `Maieutics.Agent` gains a provider-neutral child prompt/request seam and a bounded native
  media attachment path for tool results. The executable supplies applicability rules, the
  human form adapter, the agent requester/answer/discovery tools, the dedicated request
  registry, and the request routing/dispatch arm.
- Tool registration follows the profile: `Requests = None` registers no requester tool and
  auto-denies approval and process approval while cancelling elicitation; `DecisionMaker =
  Agent` routes approval, elicitation, and process-execution requests to the parent; a rich
  human frontend keeps the existing input loop. Any run that can have children registers
  `answer_request` and `list_requests`.
- Only a tagged recipient can answer. `answer_request` and the session-scoped human endpoint
  enforce the recipient check; a wrong session or run gets a typed `not_recipient` error
  without settling the request. Request records are bounded by per-requester,
  per-recipient, and process-wide caps and never enter task snapshots or `task_wait` results.
- All task blocking waits share one envelope and one wake rule: settlement, request signal,
  host callback, or timeout/cancellation; `data` is wait-only and never a snapshot field.
  `task_wait` is not child-specific — a request from any child addressed to the waiting run
  wakes it.
- Model profiles declare input media to distinguish vision-capable from text-only decision
  makers; undeclared models remain text only. Frontend clients announce consumable media on
  the events upgrade, and the session-selected media is fixed for the run.
- Tests cover base + task parallelism and `MaxInstructionCharacters`, `read_text`-gated
  skills, unconditional output instructions, applicability-scoped static plugin contributions
  (including exact-name matching), the `request_input` requester, human/agent request
  adapters, recipient authorization and `not_recipient`, the session-scoped answer endpoint,
  the `request-` wire dispatch and answer encoding, the events-upgrade media announcement,
  blocking spawn and `task_wait` sharing the wait envelope, a request from a second child
  waking a `task_wait` on the first, wait-only data (no request bodies or ids in the wait,
  no `task://` visibility), `list_requests` discovery, `Requests = None` gating every
  producer, Human/None parents answering children, an explicit Human child, detached
  children, process-execution approval, single-use agent approvals, and media
  fallback/inlining.

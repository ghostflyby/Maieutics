# ADR 0057: Agent Interaction, Schema Requests, and Output-Target Media Capabilities

Status: Implemented

Date: 2026-11-30

Amends: ADR 0028 (task wait coordination), ADR 0029 (MCP elicitation), ADR 0030
(subagent interaction, wait results, prompts, and media), ADR 0031 (detached child
profiles), ADR 0039 (skill-catalog inheritance), ADR 0044 and ADR 0045 (human
approval delivery), ADR 0049 (system prompt composition), and ADR 0050 (form adapter).

Related: ADR 0032 (content provenance), ADR 0037 (declaration approval), ADR 0041
(MCP prompt references), and ADR 0054 (form Actor transport).

## Context

An in-turn child can return a report, but it has no way to ask its parent for missing
input. The existing human approval path can present a child tool call to the parent's
human session. MCP elicitation declines child requests today. The frontend also has a
form renderer whose data contract can be reused for schema-based input. A shared request
lifecycle can serve these producers while each keeps its own decision policy.

Children also lose the configured base prompt and all additional instructions, including
instructions for tools they can still use. An agent also needs to know whether its output
target can read images: a human may be able to inspect an artifact that a text-only parent
model cannot. This is output-target capability awareness. Presentation syntax remains a
product authoring contract; the target's readable media is captured separately and reported
to the generating agent.

## Decision

### 1. Capture interaction settings at run acquisition

Each run captures its settings with the immutable profile lease. Explicit session
settings and configuration apply to subsequent runs. Connection presence affects
delivery only.

| Run | Schema recipient | Output target | Readable media |
|---|---|---|---|
| Top-level, human requests enabled | Human session | Human | Text, with Image enabled by explicit session configuration |
| Top-level, human requests disabled | None | Human | The same independently configured human media |
| In-turn child | Owning parent run | Parent agent model | Text, Structured, plus Image when that captured model declares image input |
| Detached child | None | Unattended consumer | Text, Structured |

The schema recipient and the output target are independent. `HumanRequests` enables
top-level `request_input` and schema-based MCP elicitation; disabling it suppresses those
questions and new human approvals, without changing the human output target's media.
An in-turn child's recipient is always its bound parent. Approval routing follows decision 3.
Any run that can spawn children registers
`list_requests` and `answer_request` independently of its own requester settings.

`OutputTarget` contains the target kind and its readable `OutputMedia`. A separate native
system message tells the generating agent the captured target, whether images are readable,
and how to provide text and resource references when they are not. The same captured value
governs delivery. The generating model's own image-input capability does not determine a
human target's ability to read images.

For an in-turn child the parent model consumes the report. A human frontend watching the
parent does not grant the child a richer output target. A detached child does not inherit
the spawning session's human target. Configuration and model changes affect the next
acquisition; active model/tool iterations retain the same target instruction and media.

The events endpoint's existing `media` parameter is an optional delivery filter. Attaching
or reconnecting a frontend does not select or mutate the run's output target. General
multi-view session event broadcasting is outside this decision's scope.

### 2. Keep pending decisions in a dedicated registry

The executable owns a bounded request coordinator independent of frontend connections
and task sources. A record contains `{id, kind, prompt, schema, requesterRunId?,
requesterSessionId, recipient, sourceTaskUri?, deadline}`. Its trusted `kind` is
`request`, `elicitation`, `toolApproval`, or `processApproval`, selected by the
kernel producer. REPL stdin continues to use its own `input` presentation.
The recipient is a tagged session or run identity. The optional task URI is provenance.
The coordinator gets caller and recipient identities from kernel-owned context and
the registered parent relation. Establish that relation before the child can invoke a
request producer and stop new admissions when either run begins closing. Requests and
answers stay out of task snapshots and task wait results. Wait results carry a pending
indicator.

`request_input {prompt, schema, timeoutMs?}` creates a request for the configured
recipient. The initial generic schema is a flat object of named string, number,
integer, or boolean fields. It supports required fields, string enums, and text
labels/descriptions. The shared validator rejects unsupported keywords, unknown
answer fields, duplicate keys, and values of the wrong type. It bounds the prompt,
schema, field count, and answer size. Both adapters use the same normalized schema.
A generic request is for ordinary task input. Secret fields are excluded from this
schema; MCP retains its existing human-specific secret handling.

The registry enforces per-requester, per-recipient, and process-wide caps. The generic
request defaults to 120 s, bounded by its producer and owning run. Existing producers
keep their own wait budgets. Answer, timeout, and cancellation compete for one terminal
transition. Requester/tool cancellation, source-task settlement, and closure of the
recipient run or session cancel outstanding requests. Session-owned callers outside
an Agent run, such as the REPL launch path, are bounded by their owning operation and
session. A creation rejected for capacity or missing routing completes as `cancel`.
Client disconnect alone leaves the request recoverable until its deadline or owner
cancellation.

| Answer | Registry effect |
|---|---|
| Matching recipient, valid accept | Settle as `accept` with validated values |
| Matching recipient, explicit decline or cancel | Settle with that outcome |
| Wrong recipient | `not_recipient`; keep pending |
| Malformed generic answer | `invalid_request_answer`; keep pending for correction |
| Already settled or expired | `request_not_pending`; preserve the winning outcome |

The winning generic submission succeeds once. A retry gets `request_not_pending` even
when the first reply was lost. Legacy producers retain their answer-to-domain mappings,
including denial on a malformed approval. The pending registry can release prompt,
schema, and answer bodies once the owning operation and active delivery have observed
settlement. Request bodies stay out of diagnostics. Capacity and race handling use
bounded state and observed completion owned by the coordinator.

The agent adapter lists only requests addressed to the calling run, in creation order,
with cursors over the bounded pending set. Bound pages to the caller's tool-result
budget, including framing. Reject a request at admission if it cannot fit on a page
by itself. `answer_request {requestId, action, value?}`
checks the trusted calling run before applying an answer. Generic requests and
elicitation addressed to a parent use one opaque `request-` id; the trusted producer
kind remains distinct. This permits upward questions with a single bound recipient.

Model-visible request fields and accepted values enter the normal tool transcript when
they appear in a tool call or result, including any retention, export, or provider
replay that already applies to that transcript. Return only the normalized model-visible
fields and the status needed by the caller. Human presentation frames and registry
records are transient. Approval context and raw answers stay out of the schema tools,
and secret MCP requests use the existing human path or cancel if addressed to a model.

### 3. The producer determines approval authority

The approval gates decide whether they require consent, who can grant it, and what
one affirmative answer authorizes. They then delegate transport and lifecycle to the
request coordinator. The coordinator returns a decision to the owning gate. The gate
still enforces the operation's eligibility and scope before use.

- **MCP elicitation** uses the attributable invocation's trusted session and run.
  An interactive top-level run uses the human form, a child uses its owning parent
  run, and an unattended, detached, or schema-disabled run cancels. Ambiguous
  attribution cancels. Human refusals and agent refusals map to `decline`; routing
  failure, expiration, and cancellation map to `cancel`.
- **Tool approval** retains ADR 0044's human prompt, including the existing child-to-human
  session route and session-scoped `always`. The gate uses the top-level run's captured
  human approval route for an in-turn child and checks the existing approval memory
  independently of the child's schema recipient. The existing
  `tool.approval_requested/resolved` events continue to represent tool state.
- **Process approval** retains ADR 0045's human-only single-use consent and existing
  launch predicates. The consent is tied to the captured candidate launch. A generic
  tool approval cannot authorize this operation. Session-owned REPL calls continue to
  use their verified session context.

Unattended and detached runs have no interactive human path for new run-scoped
approval requests. The gates keep their existing denial and already-authorized paths.
Disabling human requests gates top-level schema input and elicitation. Model approval would require a
separate authorization decision defining allowed operations, authority, and binding to a
trusted run and concrete call. `list_requests` and `answer_request` expose generic
questions and eligible form-mode elicitation. URL-mode and secret elicitation stay on the human path.

### 4. Coordinate blocking task waits at the tool boundary

One executable wait coordinator combines task settlement, pending requests addressed
to the caller, and the caller's remaining wait budget. Blocking `agent_spawn` and
`task_wait` use it. Task sources provide their ordinary terminal snapshots and
cancellation behavior. A task URI retains its existing read and cancel scope.

The model-facing result is `{outcome, taskUri, terminal?, requestsPending, continuation?}`.
`taskUri` always identifies the awaited task. `settled` carries its terminal snapshot
(success, failure, or task cancellation). `woken` means a request addressed to the
calling run was pending. `timed-out` ends the wait while the task remains owned by its
existing scope. Cancelling the caller run propagates ordinary run cancellation.
The asynchronous spawn path still returns the task identity immediately.
After a wake, the persisted report comes from the later settled `task_wait` result
for the same task URI. Report recovery uses whichever settled result was committed.

A new wait accepts `timeoutMs`. The coordinator clamps it to the configured maximum
and the calling run's remaining budget. A wake returns a bounded opaque continuation
tied to the caller run, task URI, and original expiry. `task_wait` accepts that
continuation on re-entry in place of `timeoutMs`. Valid continuations preserve the
original expiry, can be reused after a wake, and produce `timed-out` after expiry.
Foreign, malformed, and mismatched continuations get a typed argument error. The
budget uses an internal monotonic clock. Starting a new wait is explicit and remains
bounded by the run.

Pending is a state, so a request created before subscription still wakes the waiter.
Subscribe and test with a race-safe registry operation. Recheck pending state after
wake to handle concurrent answers. Caller cancellation wins before result commitment.
Among events eligible by the expiry, settlement takes precedence over a pending
request; preserve `requestsPending` when another request remains. A request from a
second child can wake the wait; multiple requests coalesce into the one indicator.
Discard the wait subscription on return. The wait owns no task or request lifetime.

If a wait returns with `requestsPending = true`, the tool loop returns to the model
at that batch boundary. Any remaining local calls in the same provider tool-call
batch receive a recoverable `tool_deferred_for_request` result without invocation.
Each call still gets a correlated result; the model can reissue deferred calls after
answering. Approval, elicitation and `request_input` wait for their own one decision.
Other requests stay pending for the next model opportunity or their deadline.

### 5. Deliver human requests as current session state

The frontend presents the schema through the existing input surface and can reuse the
ADR 0050 form renderer. The registry owns the live request and both the native form
and any comm projection use the same answer path.

An opt-in session event subscriber gets an initial snapshot of current human requests
followed by live additions and removals. The snapshot and live subscription have a
single ordering boundary independent of run replay. The frontend deduplicates by
request ID and closes a form on resolution, owner expiry, or replacement by a
fresh snapshot. Reconnecting after a run replay gap still recovers pending requests.
A settled run or session contributes no pending requests.

The canonical answer route is
`POST /v1/agent/sessions/{sessionId}/inputs/{requestId}`. It verifies the recorded
recipient against the addressed session under the existing process-wide bearer.
The session path asserts routing and ownership within that bearer scope. Generic
schema requests are scoped-only. REPL stdin keeps its legacy answer path. Human
elicitation and approval requests retain the legacy answer route when using their
compatibility delivery. The registry records the delivery mode at creation. Sessions with a
capable subscriber use scoped delivery, and eligible producers otherwise use legacy delivery.
The legacy route checks that mode and the prefix. A scoped record keeps its mode through
reconnect. The [frontend protocol](../../web-frontend-protocol.md#generic-schema-requests-adr-0057)
defines the subscription and answer payloads.

### 6. Compose instructions after resolving the run surface

The Agent runtime owns the captured profile and provides a provider-neutral derivation
seam. The executable supplies a single effective-profile composition step. It resolves
final local and hosted tools and capabilities first, then composes instructions.
Acquire once per run and release the acquired lease on failure or cancellation.

An in-turn child derives the configured base and model generation from its parent's
captured profile. It holds its own reference to that same generation. Re-evaluate
approved plugin declarations and active capabilities at child acquisition against
the child's final surface. Collect worker prompt contributions once per acquisition
under ADR 0049's existing budget. A detached child acquires the session's currently
selected model generation and base. Both append their own `spec.Instructions` as a
separate system message when supplied. Parent task text, parent-only sections, and
the parent's assembled prompt array stay with the parent.

Include the output authoring instructions in each run. Append the captured output-target
capability instruction as its own system message; keep it outside canonical history.
Children derive a fresh target instruction instead of inheriting the parent's assembled one.
Include the skill catalog
when the final local registry contains the built-in `read_text` tool that resolves
`skill://`. Gate other capability sections against the final surface. Preserve
independent system-message boundaries. The aggregate `MaxInstructionCharacters`
budget (default 65,536 UTF-16 units) includes the base, child instructions, source
framing, composed sections, and output-target capability instruction. Overflow fails acquisition before the first provider call.

Static `SystemPrompt` declarations may set
`appliesTo: {tools?, mcp?, extensions?}`. Every supplied category must match at least
one exact, case-sensitive name on the run's surface. `tools` matches final local tool
names, `mcp` matches server IDs backing exposed tools, and `extensions` matches active
extension-point catalog names. Unresolvable categories match nothing. Unknown entry
fields, unknown categories, and empty lists reject the static set. Validate and
fingerprint the applicability declaration under ADR 0037. Entries without
applicability and worker results `{name, content}` remain unconditional. Use MCP
prompts as user references under ADR 0041.

### 7. Deliver media according to the captured output target

The prompt includes the same output authoring contract in human, child, and unattended
runs, plus the run-specific target capability message. An image-capable target permits
image artifacts; a target without image input needs the relevant visual findings in text.
The output handling code uses that same target to select delivery. Structured results
use JSON. Binary outputs use the object store and canonical metadata with a resource
reference; this also supplies the fallback for consumers with no compatible native input.

For every provider request, including continuations and history replay, materialize
eligible image references as native content at the provider-request boundary. Keep the
canonical tool result JSON and its object references intact. Require both declared
model input and provider support for the chosen projection. Check object access at
materialization and enforce independent attachment count, per-item bytes, and aggregate
bytes per provider request. Keep referenced objects available under the canonical
history's retention policy. Missing, inaccessible, unsupported, or over-budget objects
leave the reference fallback intact. Internal binary transfer follows invariants 14 and
26. Provider encoding is applied only where the target wire format requires it.

## Implementation status

Generic requests, MCP elicitation, tool approvals, and process approvals share the process-wide
pending registry. The VS Code extension opts in from its native interaction stream.
`Maieutics:Agent:Interaction:HumanRequests` defaults to true. Setting it false suppresses
top-level human requests and new run-scoped human approvals, while preserving child-to-parent
schema clarification and existing gate decisions. A live session can override the default
through the addressed interaction route. Run admission captures the setting.

The effective-profile composer runs after the final tool registry is assembled. Child runs
keep a reference to the captured provider generation and collect their own approved
contributions and skill section. Detached children acquire the session's selected profile.
The aggregate instruction limit is configurable as `Maieutics:Agent:MaxInstructionCharacters`.
The Agent runtime captures an `AgentOutputTarget` for product runs, reports it in a separate
system instruction, and derives each in-turn child's target from the captured parent model.
The human `imageOutput` setting is independent of the `humanRequests` setting.

`read_image` stages permitted workspace images in the object store. The model must declare
`ImageInput`, and the provider adapter must support it. Each provider request can materialize
up to four distinct images, at most 4 MiB each and 12 MiB total. Provider projection uses
request-local content and prioritizes recent references when the budget is exhausted. Human
image delivery uses authenticated object links. A frontend may request those links with the
existing events `media` filter; that filter is a delivery detail, not the agent's capability source.

## Acceptance coverage

| Area | Scope | Acceptance |
|---|---|---|
| Generic requests and prompts | Run settings, request adapters, scoped answers, task wait, and effective profile composition. | A child can ask and continue the same task. Cover requests before and during wait, another child's request, a mismatched recipient, simultaneous settlement, continuation expiry, deferred calls, parent/run cancellation, reconnect with a replay gap, and a request resolved by another subscriber. For prompts, cover surface filtering, revocation, nested/detached task instructions, model reload, and lease cleanup on overflow. |
| Existing request producers | MCP elicitation and human approval delivery through the shared coordinator. | Cover ambiguous MCP attribution, schema-disabled and secret elicitation, child-to-human approvals, unattended denial, single-use process approval, and scoped versus legacy answers. |
| Output-target capability awareness | The target kind and readable media captured for the generating agent. | Verify human image support independently of the generating model's vision support; a child's target follows the captured parent model, not the human display; detached runs have their own target. Verify setting changes affect only subsequent acquisitions, the instruction persists across tool continuations, remains outside history, and counts toward the aggregate instruction budget. |
| Native media delivery | Projection for a compatible target and resource-reference fallback. | Verify initial delivery and history replay against the actual provider adapters, including reference fallback, object retention and separate byte budgets. Human delivery uses authenticated binary object reads. |

The generic frontend request messages are opt-in extensions. The task-wait envelope
and continuation are model-facing changes. Adapt tool descriptions together with the
Agent/tool integration. The canonical task status vocabulary, frontend frame ownership,
and portable snapshot format stay as specified by their owning contracts.

# AGENTS.md — Maieutics.Frontend

## Ownership

This domain is the executable's only frontend surface: the discovery file, the bearer-auth middleware for the
frontend paths, the versioned REST endpoints, and the per-session event WebSocket. It is the consumer of
`Maieutics.Commands` (command language, execution, status) and `Maieutics.Agent` (sessions, runs, transcript).

## Constraints

- The opt-in browser host serves inert `/ui/` assets and a separately authenticated, one-use
  bootstrap grant (ADR 0058). This entry never relaxes the `/v1` bearer gate. Validate the exact
  loopback listener, Host/Origin, bounded/versioned body and atomic grant consumption. Treat the
  terminal launch link as deliberate credential delivery, never as an application diagnostic.
- Only GET and HEAD on `/plugin-ui/` accept short-lived mount credentials signed with a
  dedicated key. Opaque origins may read these resources. Writes require the authenticated
  host channel under `/v1/`. Never log resource URLs or forward browser credentials.
- Every frontend API request is authenticated by the per-process bearer token compared in constant time; the events
  WebSocket may take the token as a query parameter because the browser-standard WebSocket API cannot set headers.
- Events are half-duplex (executable to frontend). The run stream never drops frames: backpressure closes the
  socket, and the client resumes with `sinceSequence` from its retained buffer.
- Every session-addressed route is served for its addressed session: a live session is used as-is, a stored
  one is lazily resumed, and an unknown id is `404 not_found`. The process keeps multiple live sessions
  (bounded, LRU-evicted when re-resumable; sessions with a run in flight are never evicted); the foreground
  session exists only as the compatibility alias behind the singular endpoints and moves on start / resume /
  fork. Concurrent *direct* turns on the *same* session fail with the typed `agent_busy` code — direct turn
  submissions are never queued (invariant 4); the server-side turn queue (`FrontendTurnQueue`, ADR 0025)
  composes on top of the single-run gate and is addressed through the `/queue` routes. The model-profile
  override is per session (`%model use` in an addressed cell, a fork's `profileId`); the configured default
  stays process-level.
- The wire is provider-neutral: no Jupyter type and no Microsoft.Extensions.AI type crosses it. Convert in
  `FrontendTranscriptMapper` / the presentation sink.
- Wire shapes live in `FrontendWireModels.cs` with source-generated JSON only (NativeAOT).

## Verification

- `dotnet test` — `FrontendApiIntegrationTests` boots the composition root with the frontend enabled and drives
  turns, replay, cancel, commands, and auth; `FrontendDenoReplPresentationTests` covers the presentation sink.

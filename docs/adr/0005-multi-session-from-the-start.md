# ADR-0005: Multi-session from the start

- **Status:** Accepted
- **Date:** 2026-06-03

## Context

Real debugging often spans several processes that start asynchronously (a host and
its workers, a parent and its children). Retrofitting multi-process support onto a
single-session core is invasive.

## Decision

Build **multiple concurrent sessions from the start**. `SessionManager` owns a
dictionary of `Session`s, each with its own engine, breakpoints and stop state.
Every session-scoped tool takes an **optional `sessionId`**; when omitted it
targets the *active* session (the only one, or the most-recently-stopped).
`wait_for_any_stop` fans stop events from all sessions into one channel so the
agent can learn which process broke first.

## Consequences

- Debugging several targets at once is a core capability, not a bolt-on.
- The "active session" convenience keeps single-target use ergonomic (no sessionId
  needed) while multi-target use stays explicit.
- Per-stop handles must be scoped per session: handles are tagged
  `(sessionId, stopId)` and stale/cross-session handles are rejected.
- Slightly more bookkeeping in the wait model (targeted vs spontaneous stops, see
  [0004](0004-wait-based-execution-model.md)).

## Alternatives considered

- **Single session, add multi later** — simpler initially, but the wait model and
  handle identity would need reworking; the user explicitly debugs multiple
  async-starting processes. Rejected.

## Update (2026-11-25)

- **What `wait_for_any_stop` fans in.** Besides stops, it now carries a process that
  exits and a lost debugger connection, when no resume was waiting for them. The
  result is a `SessionStop` with `state` `Stopped`, `Exited` or `Faulted`.
- **Stale events are skipped.** Each queued event remembers the session's stop
  sequence; when read, it is dropped unless it still describes the session (not
  resumed, not stopped again, not restarted, not removed). The tool no longer returns
  an event that is no longer true.
- **Active-session fallback.** A spontaneous stop makes its session active. When the
  active session ends, the only remaining session becomes active; with several left
  none is, and a tool called without `sessionId` fails with a message listing the ids.
  A session whose start fails is unregistered and the previously active session is
  restored.
- Session start (launch, attach, auto-attach) is transactional: a failure leaves no
  ghost session and no orphaned netcoredbg.

## Update (2026-12-14)

The consequence "handles are tagged `(sessionId, stopId)` and stale/cross-session
handles are rejected" was not what the code did until this date (GitHub issue #13).
`StopId` existed, but only to key the heap-read cache and to skip events that were no
longer true; no handle was checked. Measured on Windows with netcoredbg 3.2.0-1092:
`frameId`s were never reused and a stale one was rejected by netcoredbg itself, but
`variablesReference` restarted at 1 on every stop, so a reference from an earlier stop
read the current stop's variables, without an error, once the current stop had handed
out the same number. Now:

- **Stop ids are unique within the server process**, not counted per session, and change
  on every stop and on restart. A `stopId` from another session or an earlier run can
  therefore never equal the current one, so no session id is needed to tell them apart.
  Every stop result and every Task or node read from the heap carries its `stopId`.
- **`frameId` and `variablesReference` are the session's own numbers**, mapped to
  netcoredbg's at each stop and never reused in the process. A number that the current
  stop of that session did not hand out is refused with an error result. This holds
  whatever numbering the debugger uses, including the older netcoredbg bundled for Linux,
  where it was not measured.
- **Heap addresses cannot be checked the same way**: the address is the object's location,
  not a number the server issues. `get_task` and `get_async_callstack` take an optional
  `stopId` and refuse a stop that is not the current one; without it, the address is read
  at the current stop, as before.
- `debug_status` and `list_sessions` show `stop` only while the session is stopped, so a
  `stopId` that is no longer current is never shown as the session's stop.

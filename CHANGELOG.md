# Changelog

All notable changes to ClrVoyant are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/). The project is pre-1.0:
minor versions may contain breaking changes, and they are listed first.

To release: bump `<Version>` in `src/ClrVoyant.Server/ClrVoyant.Server.csproj`, merge,
and tag the merge commit with the same version (`v<version>`); the tag must equal the
project version or the release workflow fails.

## [Unreleased]

## [0.6.2] - 2026-12-28

### Fixed

- **Attaching to a process that is still starting no longer risks freezing it.** On Linux about 1
  attach in 400 made within 150 ms of the process's start left it stopped for good, and nothing
  released it. An attach (`debug_attach`, `debug_test`, auto-attach) now waits until the process is
  1.5 s old; older processes are attached at once, as before.
  ([#86](https://github.com/matejo-dev/ClrVoyant/issues/86))

### Documentation

- The README lists a known limitation: on Linux, ending the session of an attached process while it
  loads assemblies can leave that process frozen
  ([#88](https://github.com/matejo-dev/ClrVoyant/issues/88)).

## [0.6.1] - 2026-12-27

### Changed

- Dependencies: ModelContextProtocol and ModelContextProtocol.AspNetCore 2.5.0. They need the
  11.0 versions of ten libraries (`Microsoft.Extensions.*`, `System.Diagnostics.DiagnosticSource`)
  that .NET 10 has in an older version, so the package now ships them.

### Fixed

- **An attach that takes longer than netcoredbg's fixed 5 s no longer fails and freezes the
  process.** netcoredbg answers `0x80004005` when its limit runs out but goes on attaching; the
  server took that as a failure and disconnected before the attach was complete, which left the
  process stopped for good and refusing every later attach. `debug_attach` now waits up to 30 s
  more for it to complete, and the session works as any other. An attach the client cancels is
  also completed before it is undone, for the same reason.
  ([#81](https://github.com/matejo-dev/ClrVoyant/issues/81))

## [0.6.0] - 2026-12-23

### Breaking

- **`set_breakpoint` and `set_function_breakpoint` no longer take `hitCondition`, nor
  `set_breakpoint` `logMessage`.** They never worked: netcoredbg (3.1.3 and 3.2.0) ignores
  both without an error, so a "logpoint" logged nothing and stopped the program at every hit.
  `condition` works and stays. A client that still sends the removed arguments gets a plain
  breakpoint, as before: the server ignores arguments a tool does not have.

### Changed

- The install scripts register VS Code in Copilot's user file (`~/.copilot/mcp-config.json`,
  key `mcpServers`) instead of this repository's `.vscode/mcp.json`, whose format VS Code has
  deprecated. They also know `devin`, where Windsurf's documentation now leads.

### Fixed

- **`restart_debugging` keeps the exception filters.** The new debugger was given the
  breakpoints but not the filters set with `set_exception_breakpoints`, so a rerun went past the
  exception it was restarted to stop on.
- **With one session left, it is the active one.** After ending the active one of three
  sessions and then another by its id, calls without `sessionId` still failed asking which one.
- **`list_methods` leaves out the methods of compiler-generated types** (`MoveNext` of async
  state machines, closures), as its description said.
- Tool descriptions and `docs/tools.md` corrected where they did not match the behaviour: which
  session is active, `verified` in the breakpoint lists, exceptions nobody handles with an empty filter
  list, breakpoints in startup code, conditions running code in the target.
- **The pod recipe in `deploy/` works.** As shipped, `debug_attach` failed from the sidecar: the
  two containers did not share `/tmp`, where the .NET runtime creates the debugger's pipes. With
  that alone breakpoints still never bound, and a .NET 8 app could not be attached, because the
  sidecar lacked the app's files and runtime. The sidecar image is now built from the app's image
  (`deploy/sidecar.Dockerfile`), the manifest shares `/tmp`, and CI runs a whole session
  between two containers. The guides also say what a stop does to the app: it answers nothing,
  and stays frozen if the sidecar dies or an attach fails at netcoredbg's 5 s limit.

## [0.5.0] - 2026-12-15

### Breaking

- **`debug_stop` with `terminate: false` no longer claims to leave a launched program running: it
  ends it, and says so.** Leaving a process running is now offered only for one the session
  attached to. On Windows netcoredbg ended a launched program when it detached, whatever was
  asked; on Linux the program was usually killed with netcoredbg, and when it was not, it kept
  running with its console going nowhere. A launched program is now ended as with
  `terminate: true`, on every OS; the answer is `stopped` followed by a note
  that says why. To keep a program running after debugging, start it yourself and attach to it.
  ([#62](https://github.com/matejo-dev/ClrVoyant/issues/62))

- **`taskId` is absent until the runtime has assigned one.** The runtime assigns `Task.Id`
  only when something first reads it, so on most Tasks the field is still 0, which
  `list_tasks` and `get_task` reported as `"taskId": 0`. It is now omitted then.
  ([#27](https://github.com/matejo-dev/ClrVoyant/issues/27))

- **A completed Task no longer reports `"continuation":"System.Object"`.** On completion the
  runtime replaces a Task's continuation with a sentinel object; `list_tasks` and `get_task`
  reported its type as if something would run. They now omit `continuation` on a completed
  Task, as `get_async_graph` already reported it as `completed`.
  ([#23](https://github.com/matejo-dev/ClrVoyant/issues/23))

- **`get_variables` and `get_exception_info` no longer claim to run no code.** To show an
  object's properties, netcoredbg calls their getters in the debuggee, and a getter can
  change state (expanding a `SemaphoreSlim` creates its wait handle). The guidance used to
  set `get_variables` against `evaluate` as if it ran nothing, and both tools were marked
  read-only. The guidance and descriptions now say what runs, and both tools are marked
  not read-only, non-destructive, non-idempotent: a client that asks before running tools
  that are not read-only now asks for these two as well. netcoredbg 3.2.0 has no option to
  list children without calling getters. ([#20](https://github.com/matejo-dev/ClrVoyant/issues/20))

### Added

- **Tell a busy process from an idle one.** `debug_status` reports the processor time the
  debuggee has used (`cpuTimeMs`) and the time of the read (`readAt`); `get_output` reports
  the time of the read and when output last arrived (`lastOutputAt`). Two reads a few seconds
  apart now say whether a process that does not stop is computing or waiting, and how long it
  has been silent: before, "no output for 2 s" and "no output for 2 min" looked the same. The
  guidance says to wait with `wait_for_any_stop(timeoutMs)`, which resumes nothing, rather
  than with `continue` (GitHub issue #26).

- **`continue` and `step_*` say when the timeout ended the wait.** Their result carries
  `timedOut: true` in that case, as `wait_for_any_stop` already did. It used to be a bare
  `{"state":"Running"}`, the same answer as any other while the target runs, so a caller that
  read "the breakpoint was not hit in 20 s" from it had to remember that it had asked for a
  timeout (GitHub issue #22).

- **`asyncType` names the type an async method is written in.** `asyncMethod` alone gave
  `GetPriceAsync` for two different types' `GetPriceAsync`, so a chain going through both
  read as one method re-entering itself. Tasks from `list_tasks`, `get_task`,
  `get_async_graph` and `get_async_callstack` now also carry the declaring type, with its
  namespace; an async lambda gets the type it is written in.
  ([#25](https://github.com/matejo-dev/ClrVoyant/issues/25))

- **`get_async_graph` takes a `status` filter**, as `list_tasks` does. In a hung process
  most of the graph is completed Tasks not yet collected; `status=WaitingForActivation`
  keeps the pending ones, and `total` counts the matches.
  ([#24](https://github.com/matejo-dev/ClrVoyant/issues/24))

- **Read what a suspended async method holds.** Every Task returned by `list_tasks`,
  `get_task`, `get_async_graph` and `get_async_callstack` carries a `variablesReference`.
  `get_variables` on it lists the method's `this`, parameters and hoisted locals, or a plain
  Task's fields, and walks on from there. A method parked at an `await` has no stack frame,
  so until now its state could only be seen by breaking in it on a rerun. These variables
  are read from the heap at the stop: fields only, no getter runs, each object carries its
  `address`, fields the debugger hides (such as a primary constructor's captures) are
  listed, and the page has a `total`. It works the same on a launched or an attached
  process, on Windows and Linux. See [ADR-0014](docs/adr/0014-heap-backed-variables.md).
  ([#19](https://github.com/matejo-dev/ClrVoyant/issues/19))

### Changed

- **A rejected `evaluate` says why.** netcoredbg often answers a bare HRESULT (`error: 0x80070057`,
  `error: 0x80004005`) that says neither what was rejected nor what to try. The error now gives
  the cause measured for each code: no method matches a call (wrong name or argument count, or
  an argument not exactly of the parameter's type, since netcoredbg converts none, not even to
  `object`, or a generic method whose type arguments are not written; also `nameof`), or a call
  it cannot resolve (a type without its namespace, an unknown name, a type whose assembly the
  target has not loaded yet). A syntax kind the evaluator lacks is named with what it does accept,
  and the tool description, the playbook and `docs/tools.md` say which subset of C# it evaluates
  (GitHub issue #28).

- **A GitHub Release is created only once its version is installable from NuGet.org.**
  The release workflow used to create it seconds after the push, while NuGet.org was
  still validating and indexing the package (about 25 minutes for 0.4.0), so an install
  right after a release, or a rebuild triggered by it, would get the previous version. The
  workflow now waits up to 60 minutes; if that runs out, re-running the job finishes
  the release.

### Fixed

- **A launch netcoredbg abandons at its 5 s startup limit is made once more.** netcoredbg gives
  a program's runtime a fixed 5 s to reach it, and those 5 s also cover netcoredbg starting its
  own copy of that runtime. On a machine with a slow or busy disk, the first start of a runtime
  can take longer: on Windows CI runners, first starts took up to 4.5 s in passing runs, and 3 in
  about 85 test jobs went over. A launch made right after succeeded. The server now ends the
  abandoned attempt and the program it started, and launches once more in a new netcoredbg; the
  answer of `debug_launch` then has a `message` saying so. A file that is not a .NET program is
  abandoned both times, so its error now comes after about 10 s instead of 5, and says both
  attempts were abandoned. `restart_debugging` does not launch again this way. The abandoned
  attempt's program is held before it runs any of its own code, unless netcoredbg failed to attach
  to it, which it does not report: then that copy may have started running before it was ended.
  ([#61](https://github.com/matejo-dev/ClrVoyant/issues/61))

- **`debug_status` and `get_output` no longer pair a new state with old details.** The state
  came straight from the debugger engine, the details from what the session had recorded, and
  the engine publishes a state just before the session records its details. A read in that
  moment could say `Exited` with no exit code and no `message`, or `Stopped` with the previous
  stop and its `stopId`, as if it were current. A stop, an end or a lost debugger is now reported
  only together with its details. An end the server causes itself (`debug_stop`, a restart) is
  also no longer labelled internally as reported by the debugger.
  ([#66](https://github.com/matejo-dev/ClrVoyant/issues/66))

- **A debuggee that ends without netcoredbg reporting it no longer leaves the session Running
  forever.** With .NET 10 on Linux, the runtime's debugger component inside netcoredbg can wait
  forever on a debuggee that died while one of its events was being dispatched; netcoredbg then
  never reports the exit, and the session said Running, so `continue` and `wait_for_any_stop`
  waited out their whole timeout (seen 5 times in 9600 launches on linux-arm64). The server now
  also watches the debuggee's process: when it is gone (a zombie counts) and netcoredbg has not
  reported it within 2 s, the session becomes Exited with no exit code, and a new `message` field
  on `debug_status`, `get_output` and the stop results says that netcoredbg did not report the
  exit and what to do. If netcoredbg reports it later, its exit code is kept.
  ([#50](https://github.com/matejo-dev/ClrVoyant/issues/50))

- **On Windows, a session no longer starves the server of threads.** netcoredbg's output and
  its error stream, and the output of the `dotnet test` run behind `debug_test`, were read in a
  way that kept one .NET thread-pool thread busy per stream for as long as the process lived.
  On a 4-core Windows machine one debug session was enough to use the pool up: answers that had
  already arrived were acted on 9 to 78 s late. Breakpoints bound late, auto-attach missed
  children, and requests could fail with "got no response from netcoredbg within 30s". These
  streams are now read on threads of their own. A timeout error now also says when netcoredbg
  last sent something, and what. ([#45](https://github.com/matejo-dev/ClrVoyant/issues/45))

- **The stdio server no longer keeps a .NET thread-pool thread busy for its whole life.** The MCP
  SDK's stdio transport waited for the client's next message in a way that blocked one pool
  thread, on Windows and on Linux, while the server was idle. That thread is no longer taken from
  the server's work (tool calls, timers, debugger events): stdin is now read on a thread of its
  own. ([#54](https://github.com/matejo-dev/ClrVoyant/issues/54))

- **A launched program no longer outlives its session when netcoredbg is gone first.** When
  netcoredbg gave up on a launch (its runtime did not reach the debugger within 5 s), the program
  it had started kept running: the error said to call `debug_launch` again, and that left two
  copies. On Linux the same happened when netcoredbg died during a session: `debug_stop` did not
  end the program either. Both now end it.
  ([#60](https://github.com/matejo-dev/ClrVoyant/issues/60))

- **Documented: on linux-arm64 a launched program can crash at startup under the debugger,
  and on Linux a crash reads as exit code 1.** A runtime bug sometimes kills a .NET 9 or 10
  debuggee in its first second with a SIGSEGV on its finalizer thread: on arm64, the
  runtime's support for debuggers reads memory it may not access when it follows that
  thread's first call ([dotnet/runtime#139287](https://github.com/dotnet/runtime/issues/139287)). With `DOTNET_TieredCompilation=0` or
  `DOTNET_TC_QuickJitForLoops=0` in `debug_launch`'s `env` it was rarer in our tests, not
  gone for certain. netcoredbg reports any process killed by a signal as exit code 1, so the
  guidance and the docs now say that a 1 on Linux may be a crash. On linux-arm64 the test
  suite runs its debuggees with tiered compilation off.
  ([#44](https://github.com/matejo-dev/ClrVoyant/issues/44))

- **`debug_launch` says why a launch failed.** A `program` that does not exist used to be
  accepted: netcoredbg started the .NET host on it and the session was reported `Running`. It is now an error, and nothing is started. A launch netcoredbg abandons after its
  fixed 5 s wait for the program's runtime used to fail with a bare `Failed command
  'configurationDone' : 0x80004005`. It now says what happened and the two causes seen: a file
  that is not a .NET program, or a runtime that started too slowly (a first start on a slow or
  busy machine), so that calling it again is worth it.

- **`pause` works after an earlier stop whose thread has ended since.** Without `threadId` it
  used the thread of the last stop, and netcoredbg refuses a pause naming a thread it no longer
  lists (an idle thread-pool thread retires) with a bare `0x80004005`. The server now picks a
  live thread from the debugger's current list: the thread of the last stop if it is still there,
  else another one; the whole process stops either way. A `threadId` that is no longer a thread
  of the target is refused before anything is sent, with the live ids to choose from, and a pause
  the debugger still refuses says what to try (GitHub issue #21).

## [0.4.0] - 2026-12-14

### Breaking

- **A `frameId` or `variablesReference` from an earlier stop is an error result.** It used
  to be passed to netcoredbg, which restarts its `variablesReference` numbering on every
  stop: once the new stop had handed out the same number, an old reference silently read
  the new stop's variables. The server now hands out numbers of its own, valid at the stop
  that returned them only, so the numbers a client sees are no longer netcoredbg's. Ask
  `get_callstack` / `get_scopes` again after every `continue` or step (GitHub issue #13).
- **`debug_status` and `list_sessions` show `stop` only while the session is stopped**, as
  the tool reference already said. They used to keep showing the last stop after the target
  resumed, exited or restarted.
- **`asyncMethod` in `list_tasks` and `get_task` is the Task's own async method only**, as in
  `get_async_graph`. It used to fall back to the method of the Task's continuation, so a
  `TaskCompletionSource`'s Task or a `Task.Delay` was labelled with the method that awaits
  it. That method is still named in `continuation`'s type (GitHub issue #12).
- **An async lambda has no `asyncMethod`.** One in top-level code used to be labelled `Main`,
  the method its compiler-generated name mentions.

### Added

- **Every stop has a `stopId`**, in its `stop` object (results of `continue`, `step_*`,
  `wait_for_any_stop`, `debug_status`, `list_sessions`) and on every Task and node returned by
  `list_tasks`, `get_task`, `get_async_graph` and `get_async_callstack`. It is unique within
  the server process, across sessions and restarts.
- `get_task` and `get_async_callstack` take an optional `stopId`: when it is not the current
  stop, the call is an error result and nothing is read at that address.
- **The async graph says why a list is empty or a chain ends** (GitHub issue #12). Nodes of
  `get_async_graph` and `get_async_callstack` carry `awaitingEmptyReason` (`notSuspended`,
  `awaiterHoldsNoTask` with `awaiterType` and `awaitedObjectType`, `notAStateMachine`,
  `unknown`) and `noContinuationReason` (`none`, `notATask` with `continuationType`,
  `several`, `completed`, `unknown`); the last node of `get_async_callstack` carries
  `chainEnd`, which can also be `alreadyVisited`. A reason is given only when the data that
  shows it was read: what could not be read is `unknown`. `docs/tools.md` and the playbook
  say what these observations do not prove.
- An awaited `ValueTask` backed by a Task is followed like a Task.

### Changed

- `get_variables` with `variablesReference` 0 says that the debugger reports nothing to
  expand there, instead of passing on netcoredbg's bare `0x80004005`.
- `get_async_graph` lists every async state machine, including those whose method name is
  not recovered (async lambdas) and that await no Task, and every Task with several
  continuations (a Task awaited by more than one method). Both were left out, though other
  nodes pointed at them.

## [0.3.1] - 2026-12-14

- Tool results still omit an unknown value (a page's `total`, the last page's `nextOffset`,
  `wait_for_any_stop`'s `stop` on exit) instead of writing `"key": null`. The MCP SDK writes
  nulls by default since 2.4.1, so the server now sets that serializer option itself; the
  result shapes are the same as in 0.3.0.
- Dependencies: ModelContextProtocol and ModelContextProtocol.AspNetCore 2.4.1,
  System.Management 10.0.16.
- The package readme declares the server name for the official MCP registry
  (`io.github.matejo-dev/clrvoyant`).
- CI builds the sidecar container image and checks that the server in it answers MCP
  `initialize` over HTTP with the bearer token and refuses it (401) without.

## [0.3.0] - 2026-11-25

### Breaking

- **The tool needs the .NET 10 runtime, including ASP.NET Core**, or a newer one through
  roll-forward (it targeted .NET 8 before). Debug *targets* are unchanged: .NET 8, 9 and
  10. .NET 8 and 9 left Microsoft support on 2026-11-10; they remain supported as targets.
  .NET 11 is not validated.
- **`list_tasks`, `get_async_graph`, `list_methods` and `get_variables` return a page
  object** `{ items, total?, truncated, nextOffset? }` instead of a bare array, and take
  `max` and `offset`. `get_async_callstack` is unchanged. See
  [docs/tools.md](docs/tools.md#paging).
- **`wait_for_any_stop` has a new result shape.** It is `{ sessionId, state, stop?,
  exitCode?, message? }` (it was `{ sessionId, stop }`); `stop` is absent when the event
  is a process exit (`state: "Exited"`) or a lost debugger connection
  (`state: "Faulted"`). `{ "timedOut": true }` on timeout is unchanged. Clients that read
  `stop` without looking at `state` must be updated.
- **`debug_stop` no longer kills a process the session merely attached to.** By default
  it kills only debuggees this server started (`debug_launch`, the `debug_test` host, and
  auto-attached children of those) and detaches from attached ones, leaving them running.
  Pass `terminate: true` to kill an attached process, or `false` to detach from a launched
  one.
- **HTTP binds `127.0.0.1:3001` by default** (it bound all interfaces). To listen
  elsewhere set `CLRVOYANT_HTTP_URL`. The container image sets `http://0.0.0.0:3001`
  explicitly, so the sidecar is unaffected.
- **`CLRVOYANT_NETCOREDBG` pointing to a missing file is an error** (it used to be
  ignored and another engine used). Unset it, or point it at the executable.
- **A hand-populated or older-release download cache is refetched once.** The runtime
  download cache is now trusted only with its version stamp file; a cache without it is
  incomplete, and under `CLRVOYANT_NO_FETCH` resolution then fails. Air-gapped users with
  a pre-populated cache must provide the stamp (`netcoredbg-<version>.stamp`, next to the
  engine) or use `CLRVOYANT_NETCOREDBG`.

### Added

- Tool `get_output`: the captured stdout/stderr tail of the debuggee (64 KiB cap), with
  the session state and exit code. **35 tools** now.
- `debug_launch` accepts `env`, environment variables for the debuggee, kept across
  `restart_debugging`.
- `debug_stop` accepts `terminate`.
- `continue` and `step_*` results carry `exitCode` and `message`; `debug_status` and
  `list_sessions` carry `exitCode` once the process has exited.
- `list_processes` includes each process's `commandLine`.
- Every tool has an MCP title and read-only / destructive / idempotent hints; all tools
  honour client cancellation.
- The playbook is also sent as the MCP server instructions in the `initialize` handshake
  (`get_debug_instructions` remains for clients that do not show them).
- Packaging: the NuGet package ships `LICENSE` and `THIRD-PARTY-NOTICES.md`, and a symbol
  package (`.snupkg`) is produced.
- Releases: `SHA256SUMS`, a build-provenance attestation and a GitHub Release for each
  tag; publishing to NuGet.org uses Trusted Publishing. See
  [docs/security.md](docs/security.md#supply-chain).
- `SECURITY.md` (how to report a vulnerability), CodeQL, Dependabot, and coverage and test
  results published from CI. Install scripts back up the client configuration before
  changing it; smoke scripts take `-ServerPath` and `-Port`.

### Changed

- Tool failures reach the client as error results carrying the actionable message,
  instead of the generic "An error occurred invoking '<tool>'" the SDK substituted.
  Unexpected exceptions are prefixed with their type; stack traces stay in the server log.
  ([ADR-0012](docs/adr/0012-tool-errors-as-results.md))
- `continue` and `step_*`: a second concurrent resume on a session is rejected; a client
  cancelling the call is no longer reported as a timeout; a lost debugger connection ends
  a waiting call promptly with state `Faulted`.
- `wait_for_any_stop` no longer returns events that are no longer true (the session was
  resumed, stopped again, restarted or ended since).
- A DAP request that gets no answer fails after 30 seconds, and every request fails at
  once, with netcoredbg's exit code and stderr tail, when netcoredbg dies, instead of
  hanging.
- A failed `debug_launch` / `debug_attach` leaves no session behind (and a failed attach
  never kills the process it tried to attach to). A failed `restart_debugging` leaves
  the session `Exited` with its breakpoints.
- `debug_test` fails as soon as `dotnet test` exits, with its exit code and the end of its
  output, instead of waiting for the timeout.
- Auto-attach adopts a process only if it was created after its parent, and gives up on a
  process after 3 failed attaches. An auto-attached child inherits ownership from its
  parent session (see `debug_stop` above).
- netcoredbg is located on the first session start, not when the server starts, so the
  server answers `initialize` even where the engine is missing; the error appears on the
  first `debug_launch`/`debug_attach`/`debug_test`.
- HTTP is explicitly stateless (the MCP SDK 2.x default, now set in code); the `Bearer`
  scheme is accepted in any casing. Dependency: `ModelContextProtocol` 2.4.0.
- The container image and sidecar manifest: .NET 10 images; the manifest no longer
  contains a placeholder token Secret (create it with `kubectl create secret`), pins an
  explicit image version, sets `allowPrivilegeEscalation: false`, the `RuntimeDefault`
  seccomp profile and resource limits. A non-root / drop-all-capabilities profile is
  present only as a commented, untested block.
- The sample debuggees are built for net8.0, net9.0 and net10.0 and the runtime-sensitive
  integration tests run once per target runtime.
- `THIRD-PARTY-NOTICES.md` corrected: the `ModelContextProtocol*` packages are
  Apache-2.0 (not MIT), transitive packages are listed, and netcoredbg's copyright line
  carries its year.

### Fixed

- **Linux: the server could crash with SIGSEGV some time after `list_tasks`, `get_task` or
  `get_async_graph`.** ClrMD unloaded the runtime's data-access library (`libmscordaccore.so`)
  after each heap read, while threads that had called into it still carried a thread-exit
  destructor pointing inside it; the process died when one of those threads later retired.
  The library now stays loaded for the life of the process, one per target runtime version.
- A debuggee that received a recycled PID no longer causes unrelated processes to be
  attached, and killed on `debug_stop`.
- A rejected `continue`/`step_*` no longer leaves a waiter armed that swallowed the next
  stop.
- Task-inspection snapshots are dropped when the debuggee ends, so a recycled PID cannot
  be served a stale heap snapshot.
- Breakpoint paths are compared case-insensitively on Windows only.
- The runtime netcoredbg download is populated atomically, so an interrupted run or a
  concurrent server cannot leave a half-written engine that is trusted afterwards.

### Security

- HTTP listens on loopback by default (see Breaking).
- Failed HTTP authentications are written to the audit log with the remote address, and
  every audited call over HTTP carries `remote=<address>`; the credential presented is
  never logged.
- The bearer scheme match follows RFC 7235 (case-insensitive); the token comparison
  remains constant-time.
- `debug_stop` cannot kill a process the session only attached to unless asked to.
- Documented: `debug_launch` `env` lets an authenticated caller set variables such as
  `DOTNET_STARTUP_HOOKS` in the new process, and `list_processes` returns command lines,
  which can contain secrets. Neither adds a capability an authenticated caller did not
  already have (launching processes, evaluating code), but both are part of what the token
  grants. See [docs/security.md](docs/security.md).
- Known gap: if the process is killed while it downloads netcoredbg for the first time, a
  work directory (`<version>.<guid>.tmp`) can be left in the cache directory; nothing
  removes it. It is never trusted, but it occupies disk space.

## [0.2.1] - 2026-11-25

- Fixed `get_callstack` failing whole when a frame on the stack is managed but not IL
  (seen with WinForms on a .NET 10 desktop runtime) by bumping the bundled netcoredbg on
  Windows (GitHub issue #1); Linux keeps the netcoredbg version that runs on its glibc
  baseline.
- Packaging bundles every RID's engine with any SDK, and the produced package is verified
  to contain the engine for `win-x64`, `linux-x64` and `linux-arm64`.
- CI starts the bundled Linux engine on the oldest supported distributions.
- Build-time engine caches are version-aware (a stamp file next to the engine).

## [0.2.0] - 2026-06-05

- Offline installs: the single tool package bundles netcoredbg for `win-x64`,
  `linux-x64` and `linux-arm64`; the runtime download is only a fallback.
- Real errors from a rejected launch or attach (for example a process already owned by
  another debugger) instead of a hang or a generic message.
- Function breakpoints (`set_function_breakpoint`, `list_function_breakpoints`) and static
  method discovery (`list_methods`) for debugging without source.

## [0.1.0] - 2026-06-04

First release.

[Unreleased]: https://github.com/matejo-dev/ClrVoyant/compare/v0.6.2...HEAD
[0.6.2]: https://github.com/matejo-dev/ClrVoyant/compare/v0.6.1...v0.6.2
[0.6.1]: https://github.com/matejo-dev/ClrVoyant/compare/v0.6.0...v0.6.1
[0.6.0]: https://github.com/matejo-dev/ClrVoyant/compare/v0.5.0...v0.6.0
[0.5.0]: https://github.com/matejo-dev/ClrVoyant/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/matejo-dev/ClrVoyant/compare/v0.3.1...v0.4.0
[0.3.1]: https://github.com/matejo-dev/ClrVoyant/compare/v0.3.0...v0.3.1
[0.3.0]: https://github.com/matejo-dev/ClrVoyant/compare/v0.2.1...v0.3.0
[0.2.1]: https://github.com/matejo-dev/ClrVoyant/compare/v0.2.0...v0.2.1
[0.2.0]: https://github.com/matejo-dev/ClrVoyant/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/matejo-dev/ClrVoyant/releases/tag/v0.1.0

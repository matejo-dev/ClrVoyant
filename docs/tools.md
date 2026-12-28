# Tool reference

The complete MCP tool surface: **35 tools**. The source of truth is the code under
[`src/ClrVoyant.Server/Tools/`](../src/ClrVoyant.Server/Tools/) (one class per
concern); the `[Description]` of each tool and parameter is what an agent actually
reads. This page groups the tools and spells out their semantics. The same playbook
the agent gets from `get_debug_instructions` is also sent as the MCP server
instructions in the `initialize` handshake.

## Conventions

- **Session-scoped tools** take an optional `sessionId`. Omitted, it targets the
  *active* session: the one most recently launched, attached (auto-attach included),
  restarted, or stopped on its own. When the active session is ended, the only one left
  becomes active; if several are left none is, and the call fails and lists the ids to
  choose from. With more than one session, pass the id.
- **Execution tools** (`continue`, `step_*`) are wait-based: they block until the next
  stop, the process exit, a lost debugger connection, or the timeout, and return the
  new state ([ADR-0004](adr/0004-wait-based-execution-model.md)).
- **Introspection tools** need the target to be **stopped** and fail immediately
  otherwise (or, for a session whose debugger connection was lost, with a message
  saying so).
- **Stops are named.** Every stop has a `stopId`, in its `stop` object and on every
  Task and async node read from its heap. It changes on every stop and on
  `restart_debugging`, and is unique within the server process: a `stopId` from another
  session or from an earlier run never equals the current one. Cite it to say which
  stop an observation comes from.
- **Per-stop numbers are valid at their stop only.** A `frameId`, a `variablesReference`
  and a heap address mean something only at the stop that returned them. The server
  enforces it for the first two: a `frameId` or `variablesReference` from an earlier
  stop, an earlier run or another session is an error result, never a read of something
  else. (netcoredbg restarts its own `variablesReference` numbering on every stop, so
  the server hands out numbers of its own.) A heap address cannot be checked that way:
  pass the `stopId` it was read at to `get_task` / `get_async_callstack`.
- **Results** are JSON text. Property names are camelCase, enums are words
  (`"Stopped"`, not a number), and `null` properties are omitted. A few tools return a
  plain string. No tool advertises an output schema.
- **Hints.** Every tool declares an MCP title, the read-only hint (tools that are not
  read-only also the destructive and idempotent ones), and `openWorld=false` (a test keeps new tools from being added
  without deciding them). The tables below mark read-only tools `RO`; for the others,
  `D` means destructive and `I` idempotent. A tool marked neither is non-destructive
  and non-idempotent. The hints are advisory for the client.
- **Cancellation.** Every asynchronous tool honours a client's cancellation of the
  call. For `continue`/`step_*`/`wait_for_any_stop` it releases the wait and leaves
  the session usable: the next stop is then reported as a spontaneous one (see
  `wait_for_any_stop`). Heap reads (`list_tasks` and friends) stop walking.

## Errors

A tool that fails returns an MCP error result (`isError: true`) whose only content is
the actionable message, for example `Session 's1' is 'Running', not stopped. This
operation requires a stopped target.` or a message naming the `sessionId` to pass.
This covers the exception kinds the server throws on purpose to explain a condition
(invalid operation, bad argument, unknown session, timeout, I/O, debugger-protocol
errors). Anything else is a probable bug: the message is prefixed with the exception
type (`Unexpected NullReferenceException: ...`) and the stack trace goes to the
server log only. Client cancellation and JSON-RPC protocol errors (such as invalid
parameters) are not turned into error results. See
[ADR-0012](adr/0012-tool-errors-as-results.md).

## Paging

`list_tasks`, `get_async_graph`, `get_variables` and `list_methods` return a **page**
instead of a bare array:

```json
{ "items": [ ... ], "total": 412, "truncated": true, "nextOffset": 100 }
```

| Field | Meaning |
|---|---|
| `items` | At most `max` entries starting at `offset`. |
| `total` | Number of matching entries, when it can be counted. Omitted for `get_variables` when the debugger answers (it does not report it); present for [variables read from the heap](#variables-read-from-the-heap). |
| `truncated` | `true` when more entries exist beyond this page. |
| `nextOffset` | The `offset` to pass for the next page; omitted on the last page. `truncated` is exactly "`nextOffset` is present". |

Parameters: `max` (1-1000; default 100, except `list_methods`: 200) and `offset`
(0 or greater, default 0). Values out of range are an error result. To narrow a
result instead of paging, use the filters (`status`, `typeFilter`, `methodFilter`).
See [ADR-0013](adr/0013-bounded-paged-tool-results.md).

## Onboarding

| Tool | Parameters | Returns |
|---|---|---|
| `get_debug_instructions` `RO` | none | The playbook as text: typical loop, tool order, gotchas. |

## Sessions and lifecycle

| Tool | Parameters (default) | Returns / semantics |
|---|---|---|
| `debug_launch` | `program` (path to a built `.dll`), `args?` (string[]), `cwd?` (default: the program's folder), `stopAtEntry` (false), `env?` (name to value map) | `SessionInfo`. Breakpoints are set once the program is running: to stop in code that runs at startup, launch with `stopAtEntry`, set them at the entry stop, then `continue`. `env` is added to, and overrides, the environment inherited from the server, and is kept across `restart_debugging`. A name that is empty or contains `=` is rejected. A `program` that does not exist is an error, and nothing is started. netcoredbg gives the program's runtime a fixed 5 s to reach the debugger and abandons the launch after that. The server then ends that attempt, with anything it started, and launches once more in a new netcoredbg; when that succeeds, the answer's `message` says the launch was made twice. When both are abandoned (after about 10 s) the error says so, and that either the file is not a .NET program it can run or its runtime started too slowly (a first start on a machine with a slow or busy disk). A failed launch leaves no session behind. `restart_debugging` does not launch again this way. |
| `debug_attach` | `pid` | `SessionInfo`. Attaches to a running .NET process. A failed attach leaves no session and never kills the process it tried to attach to. A process started less than 1.5 s ago is attached once it is that old: attaching to a runtime that is still starting can freeze it. netcoredbg gives an attach a fixed 5 s, but goes on with it after that: the server waits up to 30 s more, so on a slow or busy machine the call can take that long and still succeed. If netcoredbg has not attached by then the call fails, and the process can be left **frozen**; only restarting it helps. Cancelling the call does not freeze it: the attach is completed and then undone. |
| `list_processes` `RO` | `dotnetOnly` (true) | Array of `{ pid, parentPid, name, isDotNet, commandLine? }`. `commandLine` is cut at 1000 characters (`...` marks the cut) and absent when the OS does not let the server read it. **Command lines can contain secrets** passed as arguments. On Linux `name` comes from `/proc` and is at most 15 characters. |
| `debug_test` | `testProject` (a `.csproj` or its directory), `testName?` (passed to `dotnet test --filter`), `configuration` ("Debug"), `timeoutMs` (120000) | `SessionInfo` of the attached test host. Runs `dotnet test` with `VSTEST_HOST_DEBUG=1`, reads the host's PID, attaches. Fails at once, with the exit code and the end of the output, if `dotnet test` exits first (build error, no matching test); fails with a timeout message if no PID appears in time. The `dotnet test` process tree is ended with the session. |
| `restart_debugging` `D` | `sessionId?` | `SessionInfo`. Terminates the debuggee and relaunches it with the same program, arguments, `cwd`, `env` and `stopAtEntry`; keeps the session id, all breakpoints and the exception filters. They are set again once the program is running, so code that runs at startup can pass them: launch with `stopAtEntry` to stop before it. Only for sessions created by `debug_launch`. If the relaunch fails, the session is left `Exited` with its breakpoints, and the error says so. |
| `set_auto_attach` `I` | `enabled` | `"auto-attach enabled"` or `"auto-attach disabled"`. Off by default. See [Auto-attach](#auto-attach). |
| `debug_status` `RO` | `sessionId?` | `SessionInfo` with `cpuTimeMs?` and `readAt`: the processor time (user plus kernel, in milliseconds) the debuggee has used so far, and the server's UTC time of the read. `cpuTimeMs` counts that process only, not its children; it is absent once the process has ended or when it cannot be read. On Linux it moves in clock ticks, usually 10 ms. See [busy or idle](#busy-or-idle). |
| `list_sessions` `RO` | none | Array of `SessionInfo`. |
| `debug_stop` `D` | `sessionId?`, `terminate?` (bool) | `"stopped"`, followed by a note when a program started by `debug_launch` was ended although `terminate` was false. See [Ownership](#ownership-what-debug_stop-ends). |
| `get_output` `RO` | `sessionId?`, `maxChars` (10000, at least 1) | `{ text, truncated, state, exitCode?, readAt, lastOutputAt?, message? }`: the most recent stdout/stderr of the debuggee (a bounded capture of 64 KiB; the oldest part is dropped). `truncated` is true when earlier output is not included, whether dropped by the cap or cut by `maxChars`. `readAt` is the server's UTC time of the read; `lastOutputAt` is when the server last received stdout/stderr from the debuggee, absent if none since the launch or the last restart. A process that buffers its output can have printed more than has arrived. Works in any state. For an attached process, output is captured only if the debugger relays it. |

`SessionInfo` is `{ sessionId, pid, state, stop?, exitCode?, message? }`. `state` is one of
`Starting`, `Running`, `Stopped`, `Exited`, `Faulted`. `stop` is
`{ file?, line?, reason?, threadId?, stopId }` and is present only while stopped: once
the target resumes, exits or restarts it is absent, so an earlier stop never looks
current. `exitCode` is present once the debuggee has exited and the debugger reported it.
On Linux, a process killed by a signal (a crash such as SIGSEGV, or a kill) is reported
with `exitCode` 1: netcoredbg logs the signal but does not pass it on, so 1 cannot be told
apart from a program that called `exit(1)`.

**An end netcoredbg does not report.** netcoredbg can fail to report a debuggee's end at all:
with .NET 10 on Linux, the runtime's debugger component can wait forever on a debuggee that died
while one of its events was being dispatched ([#50](https://github.com/matejo-dev/ClrVoyant/issues/50)).
So the server also watches the debuggee's process. When the process is gone (on Linux, also a
zombie that netcoredbg never reaped) and netcoredbg has still not reported it 2 s later, the
session becomes `Exited` with no `exitCode`, and `message` says that netcoredbg did not report
the exit and that netcoredbg may no longer respond: end the session with `debug_stop`, or run it
again with `restart_debugging`. A waiting `continue`/`step_*` and `wait_for_any_stop` return that
outcome. If netcoredbg reports the exit after all, its `exitCode` is kept and `message` goes
away; it is not a second event. Apart from this and from `debug_launch`'s note that the launch
was made twice, `message` is absent from `SessionInfo` and `get_output` results.

`debug_status` adds `cpuTimeMs?` and `readAt` (other tools leave them out).

### Busy or idle

Whether a process that does not stop is still working is a question for two reads, a
few seconds apart, while it runs:

- `debug_status` twice: `cpuTimeMs` growing by a large share of the wall time between the
  two `readAt` (more than all of it, with several busy threads) means it computes; growing
  little or not at all means it waits (a lock, I/O,
  a sleep, an idle loop). A stopped process does not run its code, so its CPU time stays
  nearly flat; that says nothing about the program.
- `get_output`: `readAt` minus `lastOutputAt` is how long it has printed nothing.

To wait between the two reads, call `wait_for_any_stop(timeoutMs)`: it resumes nothing
and returns early if any session stops, exits or loses its debugger. `continue` with a
timeout is not a sleep: on a stopped target it resumes execution.

### Ownership: what `debug_stop` ends

By default `debug_stop` **kills** the debuggee only if this server started it:

- a process started by `debug_launch`;
- the test host behind `debug_test` (the `dotnet test` run is always ended with the session);
- a child process auto-attached from a session of one of the above (ownership is inherited, also by grandchildren).

A process the session merely **attached** to with `debug_attach`, or an auto-attached
child of such a session, is **detached** and keeps running (on Linux it can be left frozen if
it is loading assemblies at that moment: see the README's known limitations). `terminate` overrides the
default: `true` kills even an attached process; `false` detaches from an attached
process and leaves it running.

Leaving a process running is offered only for one the session **attached** to. A process
started by `debug_launch` is always ended, also with `terminate: false`, and the answer
then says so: its console goes through the debugger, which ends with the session (on
Windows netcoredbg ends the program when it detaches; on Linux it would keep running,
writing to nothing). It ends exactly as with `terminate: true`. For a `debug_test` session the `dotnet test` run also ends with the session.
To keep a program running after debugging, start it yourself and `debug_attach` to it.

The session is removed first and always released, even if the debugger fails
to end cleanly; if the active session ends and exactly one remains, that one becomes
active.

### Auto-attach

With `set_auto_attach(true)`, a background scan (about every 750 ms) attaches .NET
processes that are children of a debugged process, as new sessions. A process is
adopted only if its parent PID matches a live debugged process **and it was created
after that parent** (a recycled PID would otherwise make unrelated processes look
like children); when the creation time is unknown the process is left alone
(`debug_attach` still works). An attach that fails is retried at most 3 times, then
the process is left alone. No suspend-at-startup: a child's first instants run before it
is attached, at least 1.5 s of them, because attaching to a runtime that is still starting
can freeze the process. A child that ends sooner is not debugged.

## Breakpoints

All of these work while the target runs or is stopped.

| Tool | Parameters (default) | Returns / semantics |
|---|---|---|
| `set_breakpoint` | `file` (absolute path), `line` (0), `content?`, `condition?`, `sessionId?` | `{ id, verified, file, line }`. Prefer `content` (the source text of the line): the line is found by matching it in the file, and `line` becomes an optional hint that only picks between several matches. Without `content`, `line` (1-based) is required. `condition` breaks only when it is true; the debugger evaluates it in the debuggee on every hit, so it runs code there and accepts [what `evaluate` accepts](#what-evaluate-accepts). There are no hit counts and no logpoints: netcoredbg ignores both. |
| `set_function_breakpoint` | `functionName` (`Method`, `Type.Method` or `Namespace.Type.Method`), `condition?`, `sessionId?` | `{ id, verified, functionName, file?, line? }`. Binds from the PDB without source: the no-source path. `file`/`line` are present only when netcoredbg reports them, which it may not do even when the PDB maps the method; the stop has them. |
| `list_breakpoints` `RO` | `sessionId?` | Array of source breakpoints `{ id, verified, file, line }`. `verified` is the state when that file's breakpoints were last sent to the debugger: one listed as `false` may have been bound since, when its assembly was loaded. |
| `list_function_breakpoints` `RO` | `sessionId?` | Array of function breakpoints; `verified` as for `list_breakpoints`. |
| `remove_breakpoint` `I` | `bpId`, `sessionId?` | `true` if it existed (source or function breakpoint), else `false`. |
| `clear_all_breakpoints` `I` | `sessionId?` | `"cleared N breakpoint(s)"` (source and function breakpoints). |
| `set_exception_breakpoints` `I` | `filters` (string[]), `sessionId?` | `"ok"`. Filters such as `all` or `user-unhandled`; an empty list removes them. An exception nobody handles stops the target whatever the filters. Kept across `restart_debugging`. |
| `list_methods` `RO` | `assemblyPath`, `typeFilter?`, `methodFilter?`, `max` (200), `offset` (0) | A [page](#paging) of `{ fullName, declaringType, method }`, read statically from the assembly metadata (no process needed). Filters are case-insensitive substrings. Compiler-generated types and members are omitted. Pass a `fullName` to `set_function_breakpoint`. |

Breakpoint ids are assigned by the server, are shared by source and function
breakpoints, and stay stable across `restart_debugging`.

## Execution

| Tool | Parameters (default) | Returns / semantics |
|---|---|---|
| `continue` | `threadId?`, `timeoutMs` (30000), `sessionId?` | `StopOutcome`. |
| `step_over`, `step_into`, `step_out` | `threadId?`, `timeoutMs` (30000), `sessionId?` | `StopOutcome`. The thread defaults to the one of the last stop; with no stop yet, `threadId` is required. |
| `pause` `I` | `threadId?`, `sessionId?` | `"pausing"`, once the request is accepted; the stop itself comes through `wait_for_any_stop`. The whole process stops; the stop is reported on one thread. `threadId` must be a thread of the target now; omitted, the server picks a live one (the thread of the last stop if it still exists, else any), because netcoredbg refuses a thread that has exited. A refused pause is an error result that says what to try. |
| `wait_for_any_stop` | `timeoutMs` (30000) | See below. |

`StopOutcome` is `{ state, stop?, exitCode?, message?, timedOut? }`:

| `state` | Meaning |
|---|---|
| `Stopped` | `stop` holds file, line, reason, thread id and `stopId`. |
| `Running` | With `timedOut: true`, the timeout passed: no stop and no exit in that time, and the target keeps running. A timeout is a result, not an error. `timedOut` is absent from every other outcome. |
| `Exited` | The process ended; `exitCode` when the debugger reported one. When the debugger did not report the end at all, `message` says so (see `SessionInfo` above). |
| `Faulted` | The debugger connection was lost (adapter died). `message` says so; the target's state is unknown. End the session with `debug_stop` and start a new one. |

Only **one resume may be in flight per session**: a second `continue`/`step_*` while
one is waiting is rejected with an error result (queueing it would silently resume the
target again at the first one's stop). A resume on an `Exited` or `Faulted` session is
also an error. A resume the client cancels is neither a stop nor a timeout; the next
real stop is reported as spontaneous.

### `wait_for_any_stop`

Blocks until **any** session has an event nobody was waiting for, then reports it:

- a stop (breakpoint, step, exception, `stopAtEntry`, a `pause`), `state: "Stopped"`;
- the process exiting, `state: "Exited"`, with `exitCode` when known (and `message` when the debugger did not report it);
- the debugger connection being lost, `state: "Faulted"`, with `message`.

The result is `{ sessionId, state, stop?, exitCode?, message? }`, or
`{ "timedOut": true }` when the timeout passes first. A session that stops
spontaneously becomes the active one. Events that are no longer true when read are
**skipped** (the session was resumed, stopped again, restarted or ended since), so a
result always describes the current state of that session. A stop consumed by a
`continue`/`step_*` that was waiting is never queued here. The tool is not read-only:
a reported event is consumed, so asking again does not return it again.

## Introspection (target stopped)

| Tool | Parameters (default) | Returns / semantics |
|---|---|---|
| `get_threads` `RO` | `sessionId?` | Array of `{ id, name }`. |
| `get_callstack` `RO` | `threadId?`, `startFrame` (0), `levels` (20), `sessionId?` | Array of `{ id, function, file?, line? }`; use `id` as `frameId`, at this stop only. |
| `get_scopes` `RO` | `frameId`, `sessionId?` | Array of `{ name, variablesReference }`. |
| `get_variables` | `variablesReference`, `max` (100), `offset` (0), `sessionId?` | A [page](#paging) of `{ name, value, type, variablesReference, address? }`; walk `variablesReference` to expand nested objects. A reference that comes from a Task is [read from the heap](#variables-read-from-the-heap), with nothing run in the debuggee. Otherwise the page is requested from the debugger itself, so a huge collection costs one bounded request; `total` is absent. Fields are read as stored, but **to show a property the debugger calls its getter** in the debuggee, which can change state (a lazily created field, a counter); netcoredbg has no option to list children without doing so. Not marked read-only for that reason. |
| `evaluate` `D` | `expression`, `frameId?` (top frame), `context?` (`repl` when omitted; also `watch`, `hover`), `sessionId?` | `{ result, type, variablesReference }`. **Executes code in the debuggee** (getters, method calls) and can change state. For plain inspection use `get_variables`, which runs no code you write (it does call property getters). See [security.md](security.md). |
| `get_exception_info` | `threadId?`, `sessionId?` | `{ typeName, description, details? }` when stopped on an exception; an empty result otherwise. The debugger reads `details` through the exception's `StackTrace` and `InnerException` getters, which run in the debuggee (a type can override `StackTrace`); not marked read-only for that reason. |

### What `evaluate` accepts

netcoredbg evaluates a subset of C#, the same with both bundled versions (3.1.3 on Linux,
3.2.0 on Windows; measured, and pinned by `EvaluateErrorTests`):

| Evaluates | Does not |
|---|---|
| names in scope (locals, parameters), member access, arithmetic, comparison and logical operators, string concatenation | casts, `new`, array creation, lambdas, assignment, `++`/`--`, `typeof`, `default`, `nameof`, `is`, `as`, `?:`, string interpolation, `await`, `checked` |
| calls to methods whose arguments have exactly the parameters' types: `n.ToString()`, `System.Math.Max(n, 3)`, `System.Math.Sqrt(4.0)` | any conversion of an argument: `System.Math.Sqrt(n)` with an `int` `n`, `System.Object.ReferenceEquals(a, b)` or `RuntimeHelpers.GetHashCode(this)` with a class instance (no conversion to `object`); members of a literal (`"abc".Length`) |
| generic methods with their type arguments written: `System.Array.Empty<int>()`, `System.Threading.Tasks.Task.FromResult<int>(1)` | type arguments left to inference: `System.Threading.Tasks.Task.FromResult(1)` |
| types named with their namespace, in an assembly the target has already loaded: `System.Int32.MaxValue`, `System.Math.PI` | `using` directives and keywords: `Math.Max`, `int.MaxValue`; a type whose assembly is not loaded yet, such as `System.Text.RegularExpressions.Regex` in a program that has not used it |

An exception thrown by the code an expression runs is not an error: it comes back as the
result, with the exception's type as `type`. A rejected expression is an error result that
says why. netcoredbg's own sentence is kept when it gives one ("The name 'x' does not exist in
the current context"). A syntax kind the evaluator lacks is named (`CastExpression`). Where it
gives only a code, the measured cause is given instead:

| netcoredbg | Cause |
|---|---|
| `error: 0x80070057` | no method matches a call: wrong name or number of arguments, or an argument whose type is not exactly the parameter's (netcoredbg converts none, not even to `object`), or a generic method whose type arguments are not written; also `nameof(...)` |
| `error: 0x80004005` | a call it cannot resolve: the name before the method is not a local, a parameter or a type named with its namespace, or the type is in an assembly the target has not loaded yet |

## Async and Tasks (ClrMD, target stopped)

Read from the target's heap at the current stop. Addresses are valid for that stop
only, and every Task and node says which stop that is (`stopId`); the heap is read once
per stop and shared by these tools. The walks run off the request thread and stop when
the call is cancelled. A process without a .NET runtime fails with an actionable
message.

| Tool | Parameters (default) | Returns / semantics |
|---|---|---|
| `list_tasks` `RO` | `status?` (case-insensitive; one of `Created`, `WaitingForActivation`, `WaitingToRun`, `Running`, `WaitingForChildrenToComplete`, `RanToCompletion`, `Canceled`, `Faulted`; any other value matches nothing), `max` (100), `offset` (0), `sessionId?` | A [page](#paging) of `{ taskId?, address, status, typeName, asyncMethod?, asyncType?, continuation?, stopId, variablesReference }`. `variablesReference` [expands into the Task's state](#variables-read-from-the-heap). `taskId` is `Task.Id`, present only once the runtime has assigned it, which it does when something first reads it. `asyncMethod` and `asyncType` are as in the graph; `continuation` is the type of what runs when it completes (for a Task an async method awaits, that type names the method); absent on a Task that has completed, whose continuations have already run. `total` counts every match of the filter. |
| `get_task` `RO` | `address` (hex `0x...` or decimal), `sessionId?`, `stopId?` | One task as above, or an empty result if the address is not a Task. A malformed address is an error result. With `stopId`, a stop that is not the current one is an error result and nothing is read; without it, the address is read at the current stop. |
| `get_async_graph` `RO` | `status?` (as for `list_tasks`), `max` (100), `offset` (0), `sessionId?` | A [page](#paging) of [async nodes](#async-nodes): every async state machine, and every other Task that continues into a Task or has several continuations; with `status`, only those in that state (`WaitingForActivation` leaves out the completed Tasks not yet collected). `total` counts every match. |
| `get_async_callstack` `RO` | `address`, `sessionId?`, `stopId?` | Array of [async nodes](#async-nodes): the continuation chain starting at the given Task. The last node has `chainEnd`, why the walk stopped there. An address that is not a Task gives `[]`. Not paged. `stopId` as for `get_task`. |

### Variables read from the heap

A suspended async method has no stack frame, so the debugger cannot show its variables. Its
state is in its state machine on the heap, and every Task the async tools return carries a
`variablesReference` into it ([ADR-0014](adr/0014-heap-backed-variables.md)). `get_variables`
takes it like any other reference:

- For an async method's Task: `this` first, then the parameters and the hoisted locals under
  their source names (`<sku>5__2` is shown as `sku`). The compiler's bookkeeping (state,
  builder, awaiters, spilled temporaries) is not listed; any other compiler-named field is
  listed under its metadata name. In an optimized build only what lives across an `await`
  is hoisted, so fewer locals exist.
- For any other Task: the Task object's fields.
- Below that, objects expand into their **fields as stored**, including those inherited and
  those the debugger hides (a primary constructor's `<name>P`, an auto-property's
  `<Name>k__BackingField`), one-dimensional arrays into their elements (`[0]`, `[1]`, ...), structs into
  their fields. **Properties and static fields are not listed**: showing a property means
  running its getter.
- Values are formatted from memory: numbers, `bool`, `char`, enums as their number,
  `decimal`, `DateTime`, `TimeSpan`, `Guid`; strings quoted, cut at 1024 characters (the
  value says so); `null`; an object as `{TypeName}`, an array as `{T[n]}`. A value that
  cannot be read is `<unreadable>`. The type of a null field whose declared type the runtime
  has not loaded is `?`.
- Every object carries `address`: two variables with the same address are the same object.
- The page has an exact `total`. The references are valid at their stop only, like any other.

Nothing runs in the debuggee on this path, unlike variables the debugger reads.

### Async nodes

`{ address, status, asyncMethod?, asyncType?, typeName, awaiting[], continuationAddress?, stopId, awaitingEmptyReason?, awaiterType?, awaitedObjectType?, noContinuationReason?, continuationType?, chainEnd?, variablesReference }`

- `variablesReference` [expands into the Task's state](#variables-read-from-the-heap), as on
  `list_tasks`.

- `asyncMethod` is the method whose state machine the Task is, when the compiler-generated
  type name gives it. It is absent for a Task that is not a state machine and for an async
  lambda, whose generated name contains the enclosing method's name, not its own.
- `asyncType` is the type that method, or the async lambda, is written in, with its
  namespace (`Shop.Pricing.CachedPriceSource`; `Outer+Inner` for a nested type). Two methods
  of the same name in different types differ here, so a method re-entered through another
  type shows. It is absent for a Task that is not a state machine.
- `awaiting` lists the Tasks the state machine is suspended on. When it is empty,
  `awaitingEmptyReason` says why:

  | Value | Meaning |
  |---|---|
  | `notSuspended` | The state machine was read and is not at an await: it is running (on some thread), has not started, or has finished. |
  | `awaiterHoldsNoTask` | Suspended at an await whose awaiter holds no Task. `awaiterType` names the awaiter; `awaitedObjectType`, when present, what it holds instead (a `ValueTask`'s source, such as a channel's read operation). |
  | `notAStateMachine` | The Task is not an async method (a `TaskCompletionSource`'s Task, `Task.Delay`, `WhenAll`, ...): it awaits nothing itself. |
  | `unknown` | The state or the awaiter could not be read. Nothing is claimed. |

- `continuationAddress` is the Task that resumes when this one completes. When it is absent,
  `noContinuationReason` says why:

  | Value | Meaning |
  |---|---|
  | `none` | Nothing is registered to run on completion. |
  | `notATask` | What runs is not a Task; `continuationType` names it (`Task+SetOnInvokeMres` is a thread blocked in `Wait` or `GetResult`). |
  | `several` | Several continuations are registered. |
  | `completed` | The Task has completed; its continuations have run. |
  | `unknown` | The continuation could not be read. |

- `chainEnd` (last node of `get_async_callstack` only) is the last node's `noContinuationReason`,
  `alreadyVisited` when its continuation is a Task already in the chain, or `unknown` when
  the next link could not be read as a Task.

These are observations at one stop, not verdicts. In particular:

- A chain that comes back to a Task already visited is a loop of continuations. It is not
  by itself a deadlock.
- A pending Task with no async method behind it (`notAStateMachine`, nothing awaiting it
  in the graph) is not proof that nobody will complete it: any code holding its
  `TaskCompletionSource` can.
- One stop cannot tell a slow wait from one that will never end: a long `Task.Delay` and a
  Task that is never completed read the same way, and differ only in the type of the
  awaited Task.

## Typical loop

1. `debug_launch` (or `list_processes`, then `debug_attach`; or `debug_test`).
2. `set_breakpoint(file, content=...)` at the suspect line.
3. `continue` returns the stop location.
4. `get_callstack`, `get_scopes`, `get_variables` to read state.
5. `list_tasks` / `get_async_graph` to see pending or stuck async work.
6. `step_*` / `continue` to narrow it down; `get_output` for what the process printed;
   `debug_stop` when done.

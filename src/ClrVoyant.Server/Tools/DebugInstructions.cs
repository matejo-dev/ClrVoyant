namespace ClrVoyant.Server.Tools;

/// <summary>
/// The debugging playbook, in one place. It is served twice: as the MCP server instructions
/// (sent in the <c>initialize</c> handshake, which clients surface on their own) and by the
/// <c>get_debug_instructions</c> tool, as a fallback for clients that ignore instructions.
/// </summary>
public static class DebugInstructions
{
    public const string Text = """
        ClrVoyant — how to debug a .NET app with these tools.

        SCOPE: .NET 8/9/10 only, x64/arm64, headless (no IDE). Build the target first; you
        debug the built .dll. You decide WHERE to break and WHAT to inspect by reading
        the source with your own tools — ClrVoyant gives you the debugger primitives.

        TYPICAL LOOP
        1. debug_launch(program=<path-to.dll>, args?, env?, stopAtEntry?) — starts a session.
           env sets environment variables for the debuggee (ASPNETCORE_ENVIRONMENT, ...).
           (Or debug_attach(pid) for an already-running process; use list_processes
           to find its pid, e.g. the app process in a shared-PID-namespace POD.)
           Breakpoints are set while the program already runs: to stop in code that runs at
           startup, launch with stopAtEntry=true, set them, then continue.
        2. set_breakpoint(file, content=<source text of the line>) — prefer 'content'
           over a raw line number; it survives miscounts and line drift. Use a 'line'
           hint only to disambiguate when the same text appears more than once.
           NO SOURCE? Use set_function_breakpoint("Namespace.Type.Method") — it binds
           from the PDB alone, so it's how you break in a deployed build you have the
           DLLs + PDBs for but not the .cs.
        3. continue() — BLOCKS until the next stop and returns the new location. So do
           step_over / step_into / step_out. No separate "wait" call after them.
        4. At a stop: get_callstack -> get_scopes(frameId) -> get_variables(ref). Walk
           variablesReference to expand nested objects. Reading is not free of side
           effects: to show an object's properties the debugger calls their getters,
           in the target. evaluate goes further and runs any expression you write: use
           it only for what get_variables cannot show.
        5. For async: list_tasks / get_async_graph / get_async_callstack — they read
           the heap at a stop and list every in-flight Task with its state, and the
           await/continuation chains between them. Every Task they return carries a
           variablesReference: get_variables on it shows a suspended async method's
           this, parameters and locals (a method with no frame to inspect), or a plain
           Task's fields. These are read from memory: fields only, no getter runs, and
           each object carries its address, so two equal addresses are one object.
        6. restart_debugging() to rerun with the same breakpoints, exception filters and env; clear_all_breakpoints
           to reset. debug_stop when done: it kills a process you launched (and children auto-attached from it), but only
           detaches from one you attached to (the process keeps running).
        7. The debuggee's stdout/stderr and exit code: get_output() returns the captured
           tail; the exit code is also in the result of continue/step when the process
           exits, and in debug_status. Read these first when debugging a crash. On Linux an
           exit code of 1 may also be a crash: the debugger reports a process killed by a
           signal (SIGSEGV, SIGKILL, ...) as 1.

        MULTI-SESSION: every session-scoped tool takes an optional sessionId; omit it to
        target the active session: the one most recently launched, attached (also by
        auto-attach), restarted or stopped on its own. With more than one, pass it. When several processes run
        asynchronously, use wait_for_any_stop() to learn which one broke, then pass its
        sessionId. set_auto_attach(true) auto-attaches .NET child processes.

        GOTCHAS
        - Introspection (threads/callstack/variables/tasks) requires the target STOPPED.
        - continue/step already block until the next stop; don't poll.
        - To wait while the target runs, call wait_for_any_stop(timeoutMs): it resumes
          nothing and returns early if any session stops or exits. Don't use continue with a
          timeout as a sleep: on a stopped target it resumes execution.
        - Busy or idle? While it runs, call debug_status twice: cpuTimeMs growing between the
          two readAt means it is working, flat means it waits (a lock, I/O, a sleep).
          get_output's lastOutputAt against its readAt says how long it has printed nothing.
        - Every stop has a stopId (in 'stop', and on every Task and async node). Cite it to say
          which stop an observation comes from. frameId, variablesReference and Task addresses
          are valid at their stop only: after continue/step, get them again. A stale frameId or
          variablesReference is refused; for an address, pass its stopId to get_task /
          get_async_callstack so a stale one is refused too.
        - Big results are paged: list_tasks, get_async_graph, get_variables and list_methods
          return { items, total, truncated, nextOffset } with at most 'max' items. When
          truncated is true, call again with offset=nextOffset for the next page; narrow
          with filters (list_tasks and get_async_graph status, list_methods
          typeFilter/methodFilter) first. For a hang, status='WaitingForActivation' keeps the
          pending Tasks and leaves out the completed ones a heap is full of.
          nextOffset is absent on the last page; total is absent for get_variables when
          the debugger answers (it does not report one), present when read from the heap.
        - A failed call returns an error result whose text says what to do (for example which
          sessionId to pass, or that the target must be stopped): read it, then fix the call.
        - Breakpoints and locals need a PDB next to the .dll; Debug is the safest
          build, but an optimized (Release) build with a PDB also works.
        - evaluate understands a subset of C#: names, member access, operators, and method
          calls, with types named with their namespace (System.Math.Max, not Math.Max) and
          already loaded by the target. Arguments must have exactly the parameters' types:
          nothing is converted, not even to object. Generic methods need their type arguments
          written (Task.FromResult<int>(1)). No casts, new, lambdas or assignment; its error
          says what was rejected.
        - Code runs in the target when you read: get_variables and get_exception_info call
          property getters to show their values (a getter can create a field lazily, count,
          log); evaluate runs whatever you write. A value that changed between two reads
          may have been changed by the first read. Variables reached from a Task's
          variablesReference are the exception: read from memory, nothing runs.
        - The async tools report what they read at one stop, and why a list is empty or a
          chain ends (awaitingEmptyReason, noContinuationReason, chainEnd; "unknown" when it
          could not be read). They do not prove more: a chain that comes back to a Task
          already visited is not a deadlock by itself, a pending Task with no async method
          behind it may still be completed by other code, and one stop cannot tell a slow
          wait from one that never ends.
        - To debug unit tests use debug_test(testProject, testName?) — it runs
          'dotnet test' suspended and attaches in one step. Set breakpoints right
          after it returns; execution resumes and hits them.
        """;
}

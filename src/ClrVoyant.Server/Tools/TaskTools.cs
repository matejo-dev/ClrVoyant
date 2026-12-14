using System.ComponentModel;
using System.Globalization;
using ClrVoyant.Core;
using ClrVoyant.Inspection;
using ModelContextProtocol.Server;

namespace ClrVoyant.Server.Tools;

/// <summary>
/// Async/Task introspection: the "Tasks window" DAP cannot provide, read from the heap of the
/// stopped target with ClrMD. The heap walks run off the request thread and stop when the client
/// cancels the call.
/// </summary>
[McpServerToolType]
public static class TaskTools
{
    [McpServerTool(Name = "list_tasks", Title = "List managed Tasks", ReadOnly = true, OpenWorld = false)]
    [Description("Enumerate the managed Tasks on the heap of a stopped target (the 'Tasks window' equivalent), with status, the async method whose state machine the Task is (absent for other Tasks and for async lambdas) and the type it is written in (asyncType, also given for a lambda), and the type of its continuation. Optionally filter by status (e.g. 'WaitingForActivation', 'Running', 'Faulted'). Returns a page { items, total, truncated, nextOffset }: at most 'max' tasks (total counts every match); when truncated, repeat with offset=nextOffset, or narrow with 'status'." + TaskReferenceNote)]
    public static Task<Page<TaskInfo>> ListTasks(
        SessionManager sessions,
        TaskInspector inspector,
        [Description("Optional status filter, case-insensitive.")] string? status = null,
        [Description("Session id; omit for the active session.")] string? sessionId = null,
        [Description("Maximum number of tasks to return in this page (1-1000).")] int max = Paging.DefaultMax,
        [Description("Number of matching tasks to skip (use the previous page's nextOffset).")] int offset = 0,
        CancellationToken cancellationToken = default)
        => OnStoppedTarget(sessions, sessionId, null, cancellationToken,
            at => WithReferences(inspector.EnumerateTasks(at.Pid, at.StopId, status, offset, max, cancellationToken), at, WithReference));

    [McpServerTool(Name = "get_task", Title = "Inspect one Task", ReadOnly = true, OpenWorld = false)]
    [Description("Inspect a single Task by its heap address (as returned by list_tasks, e.g. '0x1c3...'). Returns null if not a Task. An address names a Task only at the stop it was read at: pass that stop's 'stopId' so a stale address is refused instead of read." + TaskReferenceNote)]
    public static Task<TaskInfo?> GetTask(
        SessionManager sessions,
        TaskInspector inspector,
        [Description("Heap address, hex (0x...) or decimal.")] string address,
        [Description("Session id; omit for the active session.")] string? sessionId = null,
        [Description(StopIdParameter)] long? stopId = null,
        CancellationToken cancellationToken = default)
    {
        ulong addr = ParseAddress(address);
        return OnStoppedTarget(sessions, sessionId, stopId, cancellationToken,
            at => inspector.GetTask(at.Pid, at.StopId, addr, cancellationToken) is { } t ? WithReference(t, at) : null);
    }

    [McpServerTool(Name = "get_async_graph", Title = "Get the async await/continuation graph", ReadOnly = true, OpenWorld = false)]
    [Description("Reconstruct the async await/continuation graph of a stopped target: every async state machine, and every other Task that something async waits on, with the Tasks it is awaiting and the Task it continues into. When 'awaiting' is empty, 'awaitingEmptyReason' says why: notSuspended (running, not started or finished), awaiterHoldsNoTask (with awaiterType and awaitedObjectType, e.g. a ValueTask from a channel), notAStateMachine, or unknown (could not be read). When 'continuationAddress' is absent, 'noContinuationReason' says why: none, notATask (with continuationType, e.g. a thread blocked in Wait), several, completed, or unknown. These are observations at one stop, not verdicts: nothing here says a wait is stuck. Use addresses to correlate with list_tasks/get_task. Optionally filter by status, as list_tasks does: 'WaitingForActivation' leaves out the completed Tasks a busy heap is full of. Returns a page { items, total, truncated, nextOffset }: at most 'max' nodes (total counts every match); when truncated, repeat with offset=nextOffset, or narrow with 'status'." + TaskReferenceNote)]
    public static Task<Page<AsyncNode>> GetAsyncGraph(
        SessionManager sessions,
        TaskInspector inspector,
        [Description("Optional status filter, case-insensitive (e.g. 'WaitingForActivation').")] string? status = null,
        [Description("Session id; omit for the active session.")] string? sessionId = null,
        [Description("Maximum number of nodes to return in this page (1-1000).")] int max = Paging.DefaultMax,
        [Description("Number of nodes to skip (use the previous page's nextOffset).")] int offset = 0,
        CancellationToken cancellationToken = default)
        => OnStoppedTarget(sessions, sessionId, null, cancellationToken,
            at => WithReferences(inspector.BuildAsyncGraph(at.Pid, at.StopId, status, offset, max, cancellationToken), at, WithReference));

    [McpServerTool(Name = "get_async_callstack", Title = "Get the logical async call stack", ReadOnly = true, OpenWorld = false)]
    [Description("Follow continuation links from a starting Task address (from list_tasks) to produce the logical async call stack — the chain of async methods that resume one after another. Nodes are as in get_async_graph; the last one has 'chainEnd', why the walk stopped there: one of the noContinuationReason values, or alreadyVisited when the next Task is already in the chain (a loop of continuations, which is not by itself a deadlock). An address that is not a Task gives an empty array. An address names a Task only at the stop it was read at: pass that stop's 'stopId' so a stale address is refused instead of read." + TaskReferenceNote)]
    public static Task<IReadOnlyList<AsyncNode>> GetAsyncCallstack(
        SessionManager sessions,
        TaskInspector inspector,
        [Description("Starting Task heap address (hex 0x... or decimal).")] string address,
        [Description("Session id; omit for the active session.")] string? sessionId = null,
        [Description(StopIdParameter)] long? stopId = null,
        CancellationToken cancellationToken = default)
    {
        ulong addr = ParseAddress(address);
        return OnStoppedTarget(sessions, sessionId, stopId, cancellationToken,
            at => (IReadOnlyList<AsyncNode>)inspector.FollowContinuations(at.Pid, at.StopId, addr, cancellationToken)
                .Select(n => WithReference(n, at)).ToList());
    }

    const string TaskReferenceNote =
        " Every Task carries a variablesReference: get_variables on it lists a suspended async method's this, parameters and hoisted locals (or another Task's fields), read from the heap at this stop without running code.";

    const string StopIdParameter =
        "The 'stopId' the address was read at (every Task and node carries one). When given and not the session's current stop, the call fails instead of reading whatever is at that address now. Omit to read the current stop.";

    // The heap belongs to one stop of one process: capture it while the session is verified
    // stopped (a caller that names the stop its address comes from is refused when that is not the
    // current one), then do the (slow, blocking) heap read on the thread pool.
    static Task<T> OnStoppedTarget<T>(
        SessionManager sessions, string? sessionId, long? expectedStopId, CancellationToken ct, Func<Session.HeapRead, T> read)
    {
        var at = sessions.Resolve(sessionId).BeginHeapRead(expectedStopId);
        return Task.Run(() => read(at), ct);
    }

    // Every Task a tool returns carries a variablesReference into its state (ADR-0014).
    static TaskInfo WithReference(TaskInfo t, Session.HeapRead at) => t with { VariablesReference = at.TaskReference(ParseAddress(t.Address)) };
    static AsyncNode WithReference(AsyncNode n, Session.HeapRead at) => n with { VariablesReference = at.TaskReference(ParseAddress(n.Address)) };
    static Page<T> WithReferences<T>(Page<T> page, Session.HeapRead at, Func<T, Session.HeapRead, T> issue)
        => page with { Items = page.Items.Select(i => issue(i, at)).ToList() };

    internal static ulong ParseAddress(string address)
    {
        bool hex = address.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        bool ok = hex
            ? ulong.TryParse(address.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ulong value)
            : ulong.TryParse(address, NumberStyles.None, CultureInfo.InvariantCulture, out value);
        return ok
            ? value
            : throw new ArgumentException($"'{address}' is not a heap address: pass hex (0x1c3...) or decimal, as returned by list_tasks.");
    }
}

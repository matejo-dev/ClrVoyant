using System.Text.RegularExpressions;
using ClrVoyant.Core;
using Microsoft.Diagnostics.Runtime;

namespace ClrVoyant.Inspection;

/// <summary>
/// Enumerates managed Task objects on a target's heap via ClrMD. This is the
/// "Tasks window" capability: DAP cannot list all in-flight Tasks, so we read the
/// (stopped) process and walk the heap. Coexistence with netcoredbg owning the
/// process was validated on both OSes by the spikes.
///
/// The heap is opened per-OS (see <see cref="OpenDataTarget"/>): on Windows a PSS
/// snapshot (a frozen copy); on Linux a passive read of the live process memory
/// (read-only, no second ptrace stop — the Linux spike proved this works while
/// netcoredbg holds the process). Either way the target must be stopped, so the
/// heap is consistent for the lifetime of the read.
///
/// Reads are cached per process and reused for all queries at the same stop
/// (keyed by the session's StopId), so list_tasks + get_async_graph + get_task at
/// one breakpoint open the heap once. A per-pid lock makes reuse safe under
/// concurrent multi-session access (a target is never disposed while in use).
/// </summary>
public sealed partial class TaskInspector : IDisposable, IHeapReader
{
    // Not a primary constructor: dt/runtime are used both to initialize members and
    // again in Dispose(), which trips CS9124 (primary-ctor parameter captured into
    // state). Explicit fields are also clearer about what this type owns.
    sealed class Snapshot : IDisposable
    {
        readonly DataTarget _dt;
        public long StopId { get; }
        public ClrRuntime Runtime { get; }
        public Snapshot(long stopId, DataTarget dt, ClrRuntime runtime)
        {
            StopId = stopId;
            _dt = dt;
            Runtime = runtime;
        }
        public void Dispose() { Runtime.Dispose(); _dt.Dispose(); }
    }

    sealed class PidCache
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public Snapshot? Current;
        public bool Evicted; // guarded by Gate
    }

    readonly System.Collections.Concurrent.ConcurrentDictionary<int, PidCache> _byPid = new();

    // Run a read against a snapshot for (pid, stopId), reusing the cached one if it
    // matches the current stop, otherwise taking a fresh snapshot. Cancellation is honoured
    // while queuing for the pid's lock; the read itself checks the token as it walks.
    T Read<T>(int pid, long stopId, CancellationToken ct, Func<ClrRuntime, T> read)
    {
        while (true)
        {
            var pc = _byPid.GetOrAdd(pid, _ => new PidCache());
            pc.Gate.Wait(ct);
            try
            {
                if (pc.Evicted) continue; // the process ended while we queued: start over with a fresh entry
                if (pc.Current is null || pc.Current.StopId != stopId)
                {
                    pc.Current?.Dispose();
                    pc.Current = null;
                    var dt = OpenDataTarget(pid);
                    try { pc.Current = new Snapshot(stopId, dt, DacLibraryPin.CreateRuntimePinned(PickRuntime(dt.ClrVersions, pid))); }
                    catch { dt.Dispose(); throw; }
                }
                return read(pc.Current.Runtime);
            }
            finally { pc.Gate.Release(); }
        }
    }

    // The first CLR in the process. A process that never loaded one (a native program, or a
    // .NET app that has not started its runtime yet) has none: say so, instead of letting an
    // index error out of ClrMD's list.
    internal static ClrInfo PickRuntime(IReadOnlyList<ClrInfo> clrs, int pid)
        => clrs.Count > 0
            ? clrs[0]
            : throw new InvalidOperationException(
                $"Process {pid} has no .NET runtime loaded, so its tasks cannot be read. Attach to the managed .NET process instead (see list_processes), and wait until its runtime has started.");

    /// <summary>Drop the cached snapshot of <paramref name="pid"/>. Called when the process
    /// is gone (see <c>SessionManager.DebuggeeEnded</c>): the snapshot would otherwise stay
    /// pinned, and a later process that reuses the pid at the same stop sequence number
    /// would be served the dead one's heap. Does not block the caller: a read in progress
    /// finishes first, then the snapshot is released.</summary>
    public void Evict(int pid)
    {
        if (!_byPid.TryRemove(pid, out var pc)) return;
        _ = Task.Run(() =>
        {
            pc.Gate.Wait();
            try { pc.Evicted = true; pc.Current?.Dispose(); pc.Current = null; }
            catch { /* best effort: the process is gone */ }
            finally { pc.Gate.Release(); }
        });
    }

    /// <summary>Pids with a cached snapshot (test seam).</summary>
    internal IReadOnlyCollection<int> CachedPids => _byPid.Keys.ToList();

    // Open a ClrMD view of the (stopped) target. Windows: a PSS snapshot, a frozen
    // copy stable even if the process resumes. Linux: a passive, read-only attach
    // that reads memory through process_vm_readv without taking a second ptrace stop — the only
    // mechanism that coexists with netcoredbg's ICorDebug hold (validated by the
    // Linux spike; CreateSnapshotAndAttach is Windows-only). The target is held
    // stopped by netcoredbg for the duration, so the live read is consistent.
    static DataTarget OpenDataTarget(int pid)
        => OperatingSystem.IsWindows()
            ? DataTarget.CreateSnapshotAndAttach(pid)
            : DataTarget.AttachToProcess(pid, suspend: false);

    public void Dispose()
    {
        foreach (var pc in _byPid.Values) pc.Current?.Dispose();
        _byPid.Clear();
    }

    // System.Threading.Tasks.Task.m_stateFlags layout (runtime reference source).
    const int TASK_STATE_STARTED = 0x10000;
    const int TASK_STATE_DELEGATE_INVOKED = 0x20000;
    const int TASK_STATE_FAULTED = 0x200000;
    const int TASK_STATE_CANCELED = 0x400000;
    const int TASK_STATE_WAITING_ON_CHILDREN = 0x800000;
    const int TASK_STATE_RAN_TO_COMPLETION = 0x1000000;
    const int TASK_STATE_WAITINGFORACTIVATION = 0x2000000;

    // Patterns to recover the source method from an async state-machine type name,
    // covering: local functions (g__Name|), ordinary async methods (<Name>d__N),
    // and top-level statements (<Main>$).
    static readonly Regex[] MethodPatterns =
    {
        new(@"g__(?<m>[A-Za-z0-9_]+)\|", RegexOptions.Compiled),
        new(@"<(?<m>[A-Za-z0-9_]+)>d__\d+", RegexOptions.Compiled),
        new(@"<(?<m>[A-Za-z0-9_]+)>\$", RegexOptions.Compiled),
    };

    // An async lambda's state machine is named <LAMBDA>d, where LAMBDA (<Main>b__0_2, or
    // <<Main>$>b__0_2 in top-level code) ends in b__ and digits.
    static readonly Regex LambdaStateMachine = new(@">b__[0-9_]+>d(?!__)", RegexOptions.Compiled);

    /// <summary>One window of the managed <c>Task</c>s on the (stopped) target's heap, optionally
    /// only those whose status equals <paramref name="status"/> (case-insensitive). The heap is
    /// walked completely so the total is exact, but the status is read first and only the tasks
    /// inside the window are decoded in full.</summary>
    public Page<TaskInfo> EnumerateTasks(int pid, long stopId, string? status, int offset, int max, CancellationToken ct = default)
    {
        var page = new PageBuilder<TaskInfo>(offset, max);
        return Read(pid, stopId, ct, runtime =>
        {
            foreach (ClrObject obj in runtime.Heap.EnumerateObjects())
            {
                ct.ThrowIfCancellationRequested();
                if (obj.Type is null || !IsTask(obj.Type)) continue;
                int flags;
                try { flags = obj.ReadField<int>("m_stateFlags"); }
                catch { continue; } // not the real Task layout
                string taskStatus = StatusOf(flags);
                if (status is not null && !taskStatus.Equals(status, StringComparison.OrdinalIgnoreCase)) continue;
                page.Add(() => ReadTask(obj, taskStatus, stopId));
            }
            return page.Build();
        });
    }

    /// <summary>Read a single <c>Task</c> by its heap address (returns null if it is not a Task).</summary>
    public TaskInfo? GetTask(int pid, long stopId, ulong address, CancellationToken ct = default) => Read(pid, stopId, ct, runtime =>
    {
        var obj = runtime.Heap.GetObject(address);
        return obj.Type is not null && IsTask(obj.Type) ? TryReadTask(obj, stopId) : null;
    });

    /// <summary>One window of the async await/continuation graph: every async state machine, and
    /// every other Task that continues into a Task or has several continuations, with what it
    /// awaits and what it continues into, optionally only the nodes whose status equals
    /// <paramref name="status"/> (case-insensitive). The heap is walked completely so the total is
    /// exact; only the nodes inside the window are read in full.</summary>
    public Page<AsyncNode> BuildAsyncGraph(int pid, long stopId, string? status, int offset, int max, CancellationToken ct = default)
    {
        var nodes = new PageBuilder<AsyncNode>(offset, max);
        return Read(pid, stopId, ct, runtime =>
        {
            foreach (ClrObject obj in runtime.Heap.EnumerateObjects())
            {
                ct.ThrowIfCancellationRequested();
                if (obj.Type is null || !IsTask(obj.Type)) continue;
                int flags;
                try { flags = obj.ReadField<int>("m_stateFlags"); }
                catch { continue; }

                string taskStatus = StatusOf(flags);
                if (status is not null && !taskStatus.Equals(status, StringComparison.OrdinalIgnoreCase)) continue;
                var continuation = ReadContinuation(obj, taskStatus);
                // Every state machine is kept, whether or not its method name was recovered;
                // other Tasks only when something async waits on them.
                bool keep = IsStateMachineBox(obj.Type)
                    || continuation.Address != 0
                    || continuation.NoneReason == WaitReasons.Several;
                if (keep) nodes.Add(() => BuildNode(obj, taskStatus, continuation, stopId));
            }
            return nodes.Build();
        });
    }

    /// <summary>Follow continuation links from a starting Task, producing the logical "what
    /// resumes next" chain (the async call stack upward). The last node says in
    /// <see cref="AsyncNode.ChainEnd"/> why the walk stopped there. An address that is not a
    /// Task gives an empty chain.</summary>
    public IReadOnlyList<AsyncNode> FollowContinuations(int pid, long stopId, ulong startAddress, CancellationToken ct = default) => Read(pid, stopId, ct, runtime =>
    {
        var heap = runtime.Heap;
        var chain = new List<AsyncNode>();
        var seen = new HashSet<ulong> { startAddress };
        ulong cur = startAddress;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var obj = heap.GetObject(cur);
            int flags = 0;
            bool isTask = obj.Type is not null && IsTask(obj.Type);
            if (isTask)
            {
                try { flags = obj.ReadField<int>("m_stateFlags"); }
                catch { isTask = false; }
            }
            if (!isTask)
            {
                // The start is not a Task: no chain. A later link that cannot be read as one:
                // the walk stops at the node before it, without claiming why.
                if (chain.Count > 0) chain[^1] = chain[^1] with { ChainEnd = WaitReasons.Unknown };
                break;
            }

            string status = StatusOf(flags);
            var continuation = ReadContinuation(obj, status);
            var node = BuildNode(obj, status, continuation, stopId);
            if (continuation.Address == 0)
            {
                chain.Add(node with { ChainEnd = continuation.NoneReason });
                break;
            }
            if (!seen.Add(continuation.Address))
            {
                chain.Add(node with { ChainEnd = WaitReasons.AlreadyVisited });
                break;
            }
            chain.Add(node);
            cur = continuation.Address;
        }
        return (IReadOnlyList<AsyncNode>)chain;
    });

    static AsyncNode BuildNode(ClrObject obj, string status, ContinuationRead continuation, long stopId)
    {
        string type = obj.Type?.Name ?? "?";
        var awaited = ReadAwait(obj);
        return new AsyncNode(
            $"0x{obj.Address:x}", status, ExtractAsyncMethod(type), ExtractAsyncType(type), type,
            awaited.Awaiting, continuation.Address == 0 ? null : $"0x{continuation.Address:x}", stopId,
            awaited.EmptyReason, awaited.AwaiterType, awaited.AwaitedObjectType,
            continuation.NoneReason, continuation.Type);
    }

    // What a Task awaits: the Tasks its state machine is suspended on, or why there are none.
    readonly record struct AwaitRead(IReadOnlyList<string> Awaiting, string? EmptyReason, string? AwaiterType, string? AwaitedObjectType);

    const string StateField = "<>1__state";
    const string AwaiterFieldPrefix = "<>u__";

    // The compiler stores an async method's progress in <>1__state: -1 while it runs (or before
    // it starts), -2 once it has finished, N >= 0 while it is suspended at await number N. The
    // awaiter of that await is in one of the <>u__ fields; the others are cleared, so at a
    // suspension the only awaiter that holds anything is the current one.
    static AwaitRead ReadAwait(ClrObject box)
    {
        bool isStateMachine = IsStateMachineBox(box.Type);
        StateMachineView sm = default;
        int? state = null;
        if (isStateMachine && TryGetStateMachine(box, out sm))
        {
            try { state = sm.ReadState(); } catch { /* unreadable: the reason is unknown */ }
        }

        var tasks = new List<string>();
        string? awaiterType = null, heldType = null;
        if (state >= 0)
        {
            foreach (var f in sm.Type!.Fields)
            {
                if (f.Name is not { } name || !name.StartsWith(AwaiterFieldPrefix, StringComparison.Ordinal)) continue;
                try
                {
                    if (f.IsObjectReference)
                    {
                        // A reference-type awaiter (a custom one) is stored in an object field.
                        var awaiter = sm.ReadObject(name);
                        if (awaiter.IsNull) continue;
                        if (IsTask(awaiter.Type)) tasks.Add($"0x{awaiter.Address:x}");
                        else awaiterType ??= awaiter.Type?.Name;
                    }
                    else
                    {
                        var awaiter = sm.ReadStruct(name);
                        var held = HeldObject(awaiter, depth: 0);
                        if (held is not { } h) continue; // a cleared (default) awaiter
                        if (IsTask(h.Type)) tasks.Add($"0x{h.Address:x}");
                        else
                        {
                            awaiterType ??= awaiter.Type?.Name ?? f.Type?.Name;
                            heldType ??= h.Type?.Name;
                        }
                    }
                }
                catch { /* best-effort heap read: an unreadable awaiter is not counted as found */ }
            }
        }

        string? reason = ClassifyAwaiting(isStateMachine, state, tasks.Count, awaiterType is not null);
        return reason == WaitReasons.AwaiterHoldsNoTask
            ? new(tasks, reason, awaiterType, heldType)
            : new(tasks, reason, null, null);
    }

    /// <summary>Why a node's <c>awaiting</c> is empty, from what was read: whether the Task is
    /// a state machine, its state (null when unreadable), how many awaited Tasks were found,
    /// and whether an awaiter holding something other than a Task was found. Null when the
    /// list is not empty.</summary>
    internal static string? ClassifyAwaiting(bool isStateMachine, int? state, int tasksFound, bool nonTaskAwaiterFound)
    {
        if (!isStateMachine) return WaitReasons.NotAStateMachine;
        if (state is null) return WaitReasons.Unknown;
        if (state < 0) return WaitReasons.NotSuspended;
        if (tasksFound > 0) return null;
        return nonTaskAwaiterFound ? WaitReasons.AwaiterHoldsNoTask : WaitReasons.Unknown;
    }

    // What a struct awaiter holds: the first Task among its references (searched one nested
    // struct deep, which covers TaskAwaiter's m_task and ValueTaskAwaiter's _value._obj), or
    // else its first non-null reference; null when it holds nothing (a cleared awaiter).
    static ClrObject? HeldObject(ClrValueType value, int depth)
    {
        if (value.Type is null) return null;
        ClrObject? other = null;
        foreach (var f in value.Type.Fields)
        {
            if (f.Name is not { } name) continue;
            ClrObject? found = null;
            try
            {
                if (f.IsObjectReference)
                {
                    var o = value.ReadObjectField(name);
                    if (!o.IsNull) found = o;
                }
                else if (f.IsValueType && depth < 2)
                {
                    found = HeldObject(value.ReadValueTypeField(name), depth + 1);
                }
            }
            catch { /* best-effort heap read: this field/layout may not be present */ }
            if (found is not { } h) continue;
            if (IsTask(h.Type)) return h;
            other ??= h;
        }
        return other;
    }

    // The state machine inside a box: a class instance in an unoptimized build, a struct
    // stored in the box in an optimized one.
    readonly struct StateMachineView
    {
        readonly ClrObject _object;
        readonly ClrValueType _value;
        readonly bool _isObject;
        public StateMachineView(ClrObject o) { _object = o; _isObject = true; }
        public StateMachineView(ClrValueType v) { _value = v; }
        public ClrType? Type => _isObject ? _object.Type : _value.Type;
        /// <summary>Where its fields are read from: an object's address, or a struct's data inside the box.</summary>
        public ulong Address => _isObject ? _object.Address : _value.Address;
        /// <summary>True when <see cref="Address"/> points at a struct's data, not at an object.</summary>
        public bool Interior => !_isObject;
        public int ReadState() => _isObject ? _object.ReadField<int>(StateField) : _value.ReadField<int>(StateField);
        public ClrObject ReadObject(string field) => _isObject ? _object.ReadObjectField(field) : _value.ReadObjectField(field);
        public ClrValueType ReadStruct(string field) => _isObject ? _object.ReadValueTypeField(field) : _value.ReadValueTypeField(field);
    }

    static bool TryGetStateMachine(ClrObject box, out StateMachineView sm)
    {
        sm = default;
        bool asStruct = box.Type?.GetFieldByName("StateMachine")?.IsValueType == true;
        if (!asStruct)
        {
            try
            {
                var o = box.ReadObjectField("StateMachine");
                if (!o.IsNull && HasStateField(o.Type)) { sm = new StateMachineView(o); return true; }
            }
            catch { /* not a reference: try the struct layout */ }
        }
        try
        {
            var v = box.ReadValueTypeField("StateMachine");
            if (HasStateField(v.Type)) { sm = new StateMachineView(v); return true; }
        }
        catch { /* best-effort heap read: this field/layout may not be present */ }
        return false;
    }

    static bool HasStateField(ClrType? t) => t?.GetFieldByName(StateField) is not null;

    // What runs when a Task completes: the Task it continues into, or why there is none.
    readonly record struct ContinuationRead(ulong Address, string? NoneReason, string? Type);

    static ContinuationRead ReadContinuation(ClrObject task, string status)
    {
        ClrObject c = default;
        bool read;
        try { c = task.ReadObjectField("m_continuationObject"); read = c.IsNull || c.Type is not null; }
        catch { read = false; }
        string? typeName = read && !c.IsNull ? c.Type!.Name : null;
        string? reason = ClassifyContinuation(status, read, read && c.IsNull, read && !c.IsNull && IsTask(c.Type), typeName);
        return reason is null
            ? new(c.Address, null, null)
            : new(0, reason, reason == WaitReasons.NotATask ? typeName : null);
    }

    /// <summary>Why a node has no <c>continuationAddress</c>, from what was read: the Task's
    /// status, whether its continuation field and the object's type were read, whether it is
    /// null, whether it is a Task, and its type name. Null when the continuation is a Task.</summary>
    internal static string? ClassifyContinuation(string status, bool read, bool isNull, bool isTask, string? typeName)
    {
        if (IsCompleted(status)) return WaitReasons.Completed;
        if (!read) return WaitReasons.Unknown;
        if (isNull) return WaitReasons.None;
        if (isTask) return null;
        // The runtime keeps several continuations in a List<object>.
        return typeName?.StartsWith("System.Collections.Generic.List<", StringComparison.Ordinal) == true
            ? WaitReasons.Several
            : WaitReasons.NotATask;
    }

    /// <summary>A Task's id as reported: the runtime assigns <c>Task.Id</c> only when something first
    /// reads it, and until then the field holds 0, which is not an id.</summary>
    internal static long? AssignedId(int raw) => raw == 0 ? null : raw;

    /// <summary>The continuation type a Task reports: none once it has completed. The runtime then
    /// replaces the field with its completion sentinel, a plain object, which is not something that
    /// runs (the async graph reports the same Tasks as <see cref="WaitReasons.Completed"/>).</summary>
    internal static string? ReportedContinuation(string status, string? typeName) => IsCompleted(status) ? null : typeName;

    static bool IsCompleted(string status) => status is "RanToCompletion" or "Faulted" or "Canceled";

    static bool IsStateMachineBox(ClrType? t) => t?.Name?.Contains("AsyncStateMachineBox", StringComparison.Ordinal) == true;

    static bool IsTask(ClrType? t)
    {
        for (var cur = t; cur is not null; cur = cur.BaseType)
            if (cur.Name == "System.Threading.Tasks.Task") return true;
        return false;
    }

    static TaskInfo? TryReadTask(ClrObject obj, long stopId)
    {
        int flags;
        try { flags = obj.ReadField<int>("m_stateFlags"); }
        catch { return null; } // not the real Task layout
        return ReadTask(obj, StatusOf(flags), stopId);
    }

    static TaskInfo ReadTask(ClrObject obj, string status, long stopId)
    {
        long? id = null;
        try { id = AssignedId(obj.ReadField<int>("m_taskId")); } catch { /* best-effort heap read: this field/layout may not be present */ }

        string typeName = obj.Type!.Name ?? "?";

        string? continuation = null;
        try
        {
            var c = obj.ReadObjectField("m_continuationObject");
            if (!c.IsNull) continuation = ReportedContinuation(status, c.Type?.Name);
        }
        catch { /* best-effort heap read: this field/layout may not be present */ }

        // The async method whose state machine this Task is, as in the async graph. The method a
        // Task resumes when it completes is named in the continuation's type, not here.
        return new TaskInfo(id, $"0x{obj.Address:x}", status, typeName, ExtractAsyncMethod(typeName), ExtractAsyncType(typeName), continuation, stopId);
    }

    /// <summary>The method of an async state machine box, recovered from its type name; null for
    /// a Task that is not a state machine, and for an async lambda, which has no method name of its
    /// own (its compiler-generated name contains the enclosing method's, which is not the method
    /// that is waiting).</summary>
    internal static string? ExtractAsyncMethod(string? typeName)
    {
        if (typeName is null || !typeName.Contains("AsyncStateMachineBox")) return null;
        if (LambdaStateMachine.IsMatch(typeName)) return null;
        foreach (var pat in MethodPatterns)
        {
            var m = pat.Match(typeName);
            if (m.Success) return m.Groups["m"].Value;
        }
        return null;
    }

    /// <summary>The type an async method, or an async lambda, is written in, recovered from the
    /// name of its state machine box: the types the state machine is nested in, without the ones
    /// the compiler generates to hold lambdas (<c>&lt;&gt;c</c>, <c>&lt;&gt;c__DisplayClassN_M</c>).
    /// Null for a Task that is not a state machine. Two methods with the same name in different
    /// types differ here, not in <see cref="ExtractAsyncMethod"/>.</summary>
    internal static string? ExtractAsyncType(string? typeName)
    {
        const string Box = "AsyncStateMachineBox<";
        int start = typeName?.IndexOf(Box, StringComparison.Ordinal) ?? -1;
        if (start < 0 || !typeName!.EndsWith('>')) return null;

        // The box's type argument is the state machine, nested in the type the method is written in.
        var nested = SplitNested(typeName[(start + Box.Length)..^1]);
        int end = nested.Count - 1;
        while (end > 0 && nested[end - 1].StartsWith("<>c", StringComparison.Ordinal)) end--;
        return end == 0 ? null : string.Join('+', nested.Take(end));
    }

    // A type name split on the '+' between nested types; a '+' inside generic arguments
    // (Outer<A+B>) stays. Compiler-generated names (<<Main>$>d__0) keep their angle brackets
    // balanced, so they count as nesting the same way.
    static List<string> SplitNested(string name)
    {
        var parts = new List<string>();
        int depth = 0, from = 0;
        for (int i = 0; i < name.Length; i++)
        {
            switch (name[i])
            {
                case '<': depth++; break;
                case '>': depth--; break;
                case '+' when depth == 0: parts.Add(name[from..i]); from = i + 1; break;
            }
        }
        parts.Add(name[from..]);
        return parts;
    }

    internal static string StatusOf(int flags)
    {
        if ((flags & TASK_STATE_FAULTED) != 0) return "Faulted";
        if ((flags & TASK_STATE_CANCELED) != 0) return "Canceled";
        if ((flags & TASK_STATE_RAN_TO_COMPLETION) != 0) return "RanToCompletion";
        if ((flags & TASK_STATE_WAITING_ON_CHILDREN) != 0) return "WaitingForChildrenToComplete";
        if ((flags & TASK_STATE_DELEGATE_INVOKED) != 0) return "Running";
        if ((flags & TASK_STATE_STARTED) != 0) return "WaitingToRun";
        if ((flags & TASK_STATE_WAITINGFORACTIVATION) != 0) return "WaitingForActivation";
        return "Created";
    }
}

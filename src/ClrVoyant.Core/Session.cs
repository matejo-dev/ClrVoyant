namespace ClrVoyant.Core;

/// <summary>
/// One debugged process: an id, its engine, and the wait/stop coordination.
///
/// Event routing: a resume operation (continue/step) arms a "targeted waiter";
/// the next stop, exit or loss of the debugger connection completes that waiter and
/// is NOT treated as spontaneous. The same events with no targeted waiter (a
/// breakpoint hit while the agent was doing something else, stopAtEntry, a process
/// dying while nobody waits) raise <see cref="SpontaneousStop"/>, which the
/// SessionManager feeds into wait_for_any_stop. Only one resume operation may be in
/// flight per session. <see cref="LastStop"/> is updated on every stop so
/// debug_status always reflects the current location.
/// </summary>
public sealed class Session : IAsyncDisposable
{
    readonly object _gate = new();
    TaskCompletionSource<StopOutcome>? _targetedWaiter;

    // Server-side breakpoint store. DAP setBreakpoints replaces ALL breakpoints
    // for a source, so we keep the desired set per file and assign our own stable
    // ids (engine ids change on each re-send). All access is serialized by _bpLock.
    readonly SemaphoreSlim _bpLock = new(1, 1);
    // Keys compare the way the file system compares paths, so two spellings of one file are
    // one entry. netcoredbg itself keys sources by the exact spelling it is sent (verified on
    // Windows: clearing a file under another casing leaves its breakpoints installed), so the
    // engine must always be given the FIRST spelling seen (_bpPaths), or a re-send under a
    // different casing would stack a second, independent set on top of the first.
    static readonly StringComparer PathComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    readonly Dictionary<string, List<(int id, BreakpointRequest req)>> _bpsByFile = new(PathComparer);
    readonly Dictionary<string, string> _bpPaths = new(PathComparer);
    readonly Dictionary<int, (bool verified, int line, string file)> _bpResult = new();
    // Function breakpoints are global (DAP setFunctionBreakpoints replaces the whole
    // set), kept in their own list but sharing _bpCounter so ids are unique across
    // both kinds and _bpLock so all breakpoint mutations are serialized together.
    readonly List<(int id, FunctionBreakpointRequest req)> _fnBps = new();
    readonly Dictionary<int, FunctionBreakpoint> _fnResult = new();
    int _bpCounter;

    // Debuggee output is kept as a bounded tail (oldest dropped) so a chatty or runaway
    // process cannot grow the server without limit; get_output reads it.
    const int OutputCapacityChars = 64 * 1024;
    readonly BoundedTextTail _output = new(OutputCapacityChars);
    // UTC ticks of the last stdout/stderr received, 0 when none since the launch or restart.
    long _lastOutputTicks;
    int? _exitCode;
    // The debugger never reported the end: the engine saw the process gone on its own.
    bool _exitUnreported;
    string? _faultMessage;
    // The state the session last learned from an event (a stop, the end, a lost debugger), with
    // its details recorded under the same lock; null while it follows the engine (starting,
    // running, resuming). The engine publishes a state before it raises the event that carries
    // the details, so reporting the engine's state as is would, for a moment, pair a new state
    // with old details: Exited with no exit code and no message, or Stopped with the previous
    // stop (#66). The session reports a stop, an end or a lost debugger only once it has its
    // details. Every resume goes through ResumeAndWaitAsync, which clears it; a resume added
    // anywhere else must clear it too, or the session would read as stopped while it runs.
    SessionState? _applied;

    public string Id { get; }
    public IDebugEngine Engine { get; private set; }

    /// <summary>Reads heap-backed variablesReferences (ADR-0014). Set by the session manager;
    /// null where no heap reader is configured, and then such a reference cannot be read.</summary>
    public IHeapReader? HeapReader { get; init; }

    /// <summary>The request used to launch this session, or null if it was created
    /// by attaching to an existing process. Only launched sessions can be restarted.</summary>
    public LaunchRequest? LaunchInfo { get; internal set; }

    /// <summary>True when this server owns the debuggee's lifetime: it launched it
    /// (debug_launch) or started the process that hosts it (debug_test). An attached
    /// session leaves the process it merely attached to running when it ends.</summary>
    public bool OwnsDebuggee => LaunchInfo is not null || OwnedResource is not null || OwnedByParent;

    /// <summary>True for a process auto-attached as a child of a session whose debuggee
    /// this server owns: it belongs to a process tree the server started, so it ends with
    /// its session. Propagates to grandchildren through <see cref="OwnsDebuggee"/>.</summary>
    internal bool OwnedByParent { get; set; }

    /// <summary>An external resource whose lifetime is tied to this session and is
    /// disposed when the session ends (e.g. the <c>dotnet test</c> driver process
    /// behind a test-debug session). Optional; null for ordinary sessions.</summary>
    public IAsyncDisposable? OwnedResource { get; set; }

    // Stop ids and per-stop handles are numbered process-wide, never per session: a number taken
    // from another session, or from before a restart, then cannot coincide with a current one.
    static long s_lastStopId;
    static int s_lastHandle;
    static long NextStopId() => Interlocked.Increment(ref s_lastStopId);

    /// <summary>The current stop's id: changes on every stop and on restart, and is unique
    /// within the server process. Heap reads are cached per (pid, StopId), and every result read
    /// at a stop carries it. 0 until the session first stops.</summary>
    public long StopId { get; private set; }
    public StopLocation? LastStop { get; private set; }

    // The frame ids and variables references handed out at the current stop (see StopHandles).
    StopHandles _handles = new();

    /// <summary>Raised for a stop, exit or lost debugger connection that no resume
    /// operation was waiting for. The <c>long</c> is <see cref="StopId"/> at that moment;
    /// <see cref="IsCurrent"/> uses it to tell whether the event is still true when it is
    /// read later.</summary>
    public event Action<Session, SessionStop, long>? SpontaneousStop;

    /// <summary>Raised with the process id when a process this session debugged is gone:
    /// it exited, the debugger connection was lost, a restart replaced it, or the session
    /// was disposed (an attached process may still be alive, but is no longer debugged).
    /// Lets owners of per-process caches drop them before the pid is reused.</summary>
    public event Action<int>? DebuggeeEnded;

    public Session(string id, IDebugEngine engine)
    {
        Id = id;
        Engine = engine;
        Subscribe(engine);
    }

    void Subscribe(IDebugEngine engine)
    {
        engine.Stopped += OnStopped;
        engine.Exited += OnExited;
        engine.LateExitCode += OnLateExitCode;
        engine.Faulted += OnFaulted;
        engine.Output += OnOutput;
    }

    void Unsubscribe(IDebugEngine engine)
    {
        engine.Stopped -= OnStopped;
        engine.Exited -= OnExited;
        engine.LateExitCode -= OnLateExitCode;
        engine.Faulted -= OnFaulted;
        engine.Output -= OnOutput;
    }

    /// <summary>The session's state as it reports it: a stop, an end or a lost debugger once the
    /// session has recorded its details, and the engine's starting or running state otherwise.</summary>
    public SessionState State { get { var engine = Engine.State; lock (_gate) return StateLocked(engine); } }

    // A stop, an end or a lost debugger the engine has published but whose event has not reached
    // the session yet still reads as running: the event follows at once.
    SessionState StateLocked(SessionState engine) =>
        _applied ?? (engine is SessionState.Starting or SessionState.Running ? engine : SessionState.Running);
    public int Pid => Engine.Pid;
    /// <summary>Exit code of the debuggee once it has exited and the debugger reported it.</summary>
    public int? ExitCode { get { lock (_gate) return _exitCode; } }
    /// <summary>Why the session's state needs explaining: set while the debuggee has ended without
    /// the debugger reporting it (so its exit code is unknown); null otherwise.</summary>
    public string? Message { get { lock (_gate) return ExitMessageLocked(); } }
    /// <summary>Why the debugger connection was lost, once the engine reported it.</summary>
    public string? FaultMessage { get { lock (_gate) return _faultMessage; } }
    /// <summary>The session as tools report it. The stop is shown only while stopped: after a
    /// resume, an earlier stop (and its id) would look current.</summary>
    public SessionInfo ToInfo()
    {
        var engine = Engine.State;
        lock (_gate)
        {
            var state = StateLocked(engine);
            return new(Id, Pid, state, state == SessionState.Stopped ? LastStop : null, _exitCode, Message: ExitMessageLocked());
        }
    }

    /// <summary>The last <paramref name="maxChars"/> characters of the debuggee's captured output.</summary>
    public SessionOutput GetOutput(int maxChars)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxChars, 1);
        // The time of the last output is read before the text, and stamped after the append:
        // the text then holds at least the output that time names, never less.
        long lastTicks = Interlocked.Read(ref _lastOutputTicks);
        // Read the flag first: output arriving in between can only make it more true.
        bool dropped = _output.Dropped;
        string text = _output.GetTail(maxChars);
        var engine = Engine.State;
        SessionState state;
        int? exitCode;
        string? message;
        lock (_gate) { state = StateLocked(engine); exitCode = _exitCode; message = ExitMessageLocked(); }
        return new SessionOutput(text, dropped || _output.Length > text.Length, state, exitCode,
            DateTimeOffset.UtcNow, lastTicks == 0 ? null : new DateTimeOffset(lastTicks, TimeSpan.Zero), message);
    }

    void OnStopped(StopLocation loc)
    {
        long seq;
        TaskCompletionSource<StopOutcome>? waiter;
        lock (_gate)
        {
            seq = StopId = NextStopId();
            loc = loc with { StopId = seq };
            LastStop = loc;
            _applied = SessionState.Stopped;
            _handles = new();
            waiter = TakeWaiterLocked();
        }
        Deliver(waiter, new StopOutcome(SessionState.Stopped, loc), new SessionStop(Id, loc), seq);
    }

    void OnOutput(DebugOutput o)
    {
        // The debugger's own chatter (module loads, etc.) is not the debuggee's output.
        if (o.Category is not ("stdout" or "stderr")) return;
        _output.Append(o.Text);
        Interlocked.Exchange(ref _lastOutputTicks, DateTimeOffset.UtcNow.UtcTicks);
    }

    void OnExited(DebuggeeExit exit)
    {
        long seq;
        string? message;
        TaskCompletionSource<StopOutcome>? waiter;
        lock (_gate)
        {
            _exitCode = exit.ExitCode;
            _exitUnreported = exit.Source == ExitSource.ProcessWatch;
            _applied = SessionState.Exited;
            message = ExitMessageLocked();
            seq = StopId;
            waiter = TakeWaiterLocked();
        }
        Deliver(waiter, new StopOutcome(SessionState.Exited, null, exit.ExitCode, message),
            new SessionStop(Id, null, SessionState.Exited, exit.ExitCode, message), seq);
        RaiseDebuggeeEnded(Pid);
    }

    // The debugger reported the exit after the engine had ended the session without it: keep the
    // code, which also clears the message. The end was already delivered; nothing is raised again.
    void OnLateExitCode(int code)
    {
        lock (_gate) { if (_exitUnreported && _exitCode is null) _exitCode = code; }
    }

    string? ExitMessageLocked() => _exitUnreported && _exitCode is null
        ? $"The debuggee (pid {Pid}) ended, but netcoredbg did not report the exit, so its exit code is unknown. " +
          "netcoredbg may no longer respond: end the session with debug_stop, or run it again with restart_debugging."
        : null;

    void OnFaulted(string reason)
    {
        long seq;
        TaskCompletionSource<StopOutcome>? waiter;
        lock (_gate) { _faultMessage = reason; _applied = SessionState.Faulted; seq = StopId; waiter = TakeWaiterLocked(); }
        string lost = LostMessage(reason);
        Deliver(waiter, new StopOutcome(SessionState.Faulted, null, Message: lost),
            new SessionStop(Id, null, SessionState.Faulted, Message: lost), seq);
        RaiseDebuggeeEnded(Pid);
    }

    // A resume operation waiting for this event consumes it; otherwise it is spontaneous.
    void Deliver(TaskCompletionSource<StopOutcome>? waiter, StopOutcome outcome, SessionStop spontaneous, long seq)
    {
        if (waiter is not null) waiter.TrySetResult(outcome);
        else SpontaneousStop?.Invoke(this, spontaneous, seq);
    }

    void RaiseDebuggeeEnded(int pid)
    {
        if (pid > 0) DebuggeeEnded?.Invoke(pid);
    }

    static string LostMessage(string reason) =>
        $"The debugger connection was lost ({reason}); the target's state is unknown. End the session with debug_stop and start a new one.";

    /// <summary>Whether <paramref name="queued"/>, raised through <see cref="SpontaneousStop"/>
    /// when the stop sequence was <paramref name="stopId"/>, still describes this session: a
    /// stop only while the session is still stopped at that same stop (not resumed, not
    /// stopped again); an exit or a lost connection only while the session is still in that
    /// state of the same run (a restart starts a new run).</summary>
    public bool IsCurrent(SessionStop queued, long stopId)
    {
        lock (_gate) { if (StopId != stopId) return false; }
        return queued.State == State;
    }

    TaskCompletionSource<StopOutcome>? TakeWaiterLocked()
    {
        var w = _targetedWaiter;
        _targetedWaiter = null;
        return w;
    }

    // Disarm our waiter if it is still the armed one, so the next real event is not swallowed.
    void DisarmWaiter(TaskCompletionSource<StopOutcome> mine)
    {
        lock (_gate) { if (ReferenceEquals(_targetedWaiter, mine)) _targetedWaiter = null; }
    }

    /// <summary>Send a resume command and wait for the next stop, the process exiting, the
    /// debugger connection being lost, or the timeout. On timeout the target is left running
    /// and the outcome says <see cref="StopOutcome.TimedOut"/>.
    /// If the command is rejected, or <paramref name="ct"/> is cancelled, the waiter is disarmed
    /// so the next real stop is reported as spontaneous instead of being swallowed; cancellation
    /// surfaces as <see cref="OperationCanceledException"/>, never as a timeout. Only one resume
    /// may be in flight: a second one is rejected, because queuing it would silently resume the
    /// target again at the first one's stop.</summary>
    public async Task<StopOutcome> ResumeAndWaitAsync(Func<Task> sendCommand, TimeSpan timeout, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var tcs = new TaskCompletionSource<StopOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        var engine = Engine.State;
        SessionState? stoppedAt;
        long armedAt;
        lock (_gate)
        {
            var state = StateLocked(engine);
            if (state == SessionState.Faulted) throw new InvalidOperationException(FaultedMessage());
            if (state == SessionState.Exited)
                throw new InvalidOperationException(
                    $"Session '{Id}' has exited{(_exitCode is int c ? $" with code {c}" : "")}; there is nothing to resume. Use restart_debugging or debug_launch.");
            if (_targetedWaiter is not null)
                throw new InvalidOperationException(
                    $"Session '{Id}' already has a continue/step in progress. Wait for it to return (or call pause) before resuming again.");
            _targetedWaiter = tcs;
            // From here the target is resuming: the stop it was at is no longer current. Cleared
            // before the command, so a stop that comes back at once is not erased after it.
            stoppedAt = _applied;
            armedAt = StopId;
            _applied = null;
        }

        try { await sendCommand(); }
        catch
        {
            DisarmWaiter(tcs);
            // The command was refused: the target is still where it was, unless an event came since.
            lock (_gate) { if (_applied is null && StopId == armedAt) _applied = stoppedAt; }
            throw;
        }

        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(timeout);
        try
        {
            await tcs.Task.WaitAsync(window.Token);
        }
        catch (OperationCanceledException)
        {
            DisarmWaiter(tcs);
            // An event that won the race against the timeout or cancellation is not lost.
            if (!tcs.Task.IsCompletedSuccessfully)
            {
                ct.ThrowIfCancellationRequested();
                return new StopOutcome(State, null, TimedOut: true); // the target keeps running
            }
        }

        var outcome = tcs.Task.Result;
        return outcome.State == SessionState.Stopped
            ? outcome with { Stop = await EnrichAsync(outcome.Stop!, ct) }
            : outcome;
    }

    string FaultedMessage() =>
        $"Session '{Id}' lost its debugger connection ({FaultMessage ?? "the debugger ended"}); the target's state is unknown. End it with debug_stop and start a new session.";

    /// <summary>Fill file/line on a stop by reading the top stack frame.</summary>
    public async Task<StopLocation> EnrichAsync(StopLocation loc, CancellationToken ct = default)
    {
        if (loc.ThreadId is not int tid) return loc;
        long seq;
        lock (_gate) seq = StopId;
        try
        {
            var frames = await Engine.GetStackTraceAsync(tid, 0, 1, ct);
            if (frames.Count > 0)
            {
                var enriched = loc with { File = frames[0].File, Line = frames[0].Line };
                // Only the stop that was enriched may be recorded: the target may have moved on.
                lock (_gate) { if (StopId == seq) LastStop = enriched; }
                return enriched;
            }
        }
        catch { /* best effort */ }
        return loc;
    }

    public void EnsureStopped()
    {
        var state = State;
        if (state == SessionState.Stopped) return;
        throw new InvalidOperationException(state == SessionState.Faulted
            ? FaultedMessage()
            : $"Session '{Id}' is '{state}', not stopped. This operation requires a stopped target.");
    }

    // --- Breakpoints (allowed while running) ---

    /// <summary>Set a source breakpoint from what a caller can actually supply: a 1-based line,
    /// or the text of the target line. With <paramref name="content"/> the line is resolved by
    /// matching that text in the file (<see cref="BreakpointLocator"/>) and
    /// <c>req.Line</c> is only a hint (0 = none) that picks between several matches.</summary>
    /// <exception cref="ArgumentException">Neither a valid line nor content was given.</exception>
    public async Task<Breakpoint> AddSourceBreakpointAsync(string file, BreakpointRequest req, string? content, CancellationToken ct = default)
    {
        if (content is not null)
            req = req with { Line = await BreakpointLocator.ResolveInFileAsync(file, content, req.Line > 0 ? req.Line : null, ct) };
        else if (req.Line < 1)
            throw new ArgumentException("Provide either a 1-based 'line' or the 'content' of the line to match.");
        return await AddBreakpointAsync(file, req, ct);
    }

    public async Task<Breakpoint> AddBreakpointAsync(string file, BreakpointRequest req, CancellationToken ct = default)
    {
        string fullPath = Path.GetFullPath(file);
        await _bpLock.WaitAsync(ct);
        try
        {
            if (!_bpPaths.TryGetValue(fullPath, out var path)) _bpPaths[fullPath] = path = fullPath;
            int id = ++_bpCounter;
            if (!_bpsByFile.TryGetValue(path, out var list)) { list = new(); _bpsByFile[path] = list; }
            list.Add((id, req));
            await ResendAsync(path, ct);
            var r = _bpResult[id];
            return new Breakpoint(id, r.verified, r.file, r.line);
        }
        finally { _bpLock.Release(); }
    }

    /// <summary>Set a function (method-name) breakpoint. Binds from the PDB without a
    /// source file or line — the no-source case (deployed DLLs + PDBs). The whole set
    /// is re-sent on every change because DAP setFunctionBreakpoints is replace-all.</summary>
    public async Task<FunctionBreakpoint> AddFunctionBreakpointAsync(FunctionBreakpointRequest req, CancellationToken ct = default)
    {
        await _bpLock.WaitAsync(ct);
        try
        {
            int id = ++_bpCounter;
            _fnBps.Add((id, req));
            await ResendFunctionsAsync(ct);
            return _fnResult[id];
        }
        finally { _bpLock.Release(); }
    }

    public async Task<bool> RemoveBreakpointAsync(int bpId, CancellationToken ct = default)
    {
        await _bpLock.WaitAsync(ct);
        try
        {
            foreach (var (path, list) in _bpsByFile)
            {
                int idx = list.FindIndex(e => e.id == bpId);
                if (idx < 0) continue;
                list.RemoveAt(idx);
                _bpResult.Remove(bpId);
                await ResendAsync(path, ct);
                return true;
            }

            int fnIdx = _fnBps.FindIndex(e => e.id == bpId);
            if (fnIdx >= 0)
            {
                _fnBps.RemoveAt(fnIdx);
                _fnResult.Remove(bpId);
                await ResendFunctionsAsync(ct);
                return true;
            }
            return false;
        }
        finally { _bpLock.Release(); }
    }

    public async Task<IReadOnlyList<Breakpoint>> ListBreakpointsAsync(CancellationToken ct = default)
    {
        await _bpLock.WaitAsync(ct);
        try
        {
            var result = new List<Breakpoint>();
            foreach (var (_, list) in _bpsByFile)
                foreach (var (id, _) in list)
                    if (_bpResult.TryGetValue(id, out var r))
                        result.Add(new Breakpoint(id, r.verified, r.file, r.line));
            return result;
        }
        finally { _bpLock.Release(); }
    }

    public async Task<IReadOnlyList<FunctionBreakpoint>> ListFunctionBreakpointsAsync(CancellationToken ct = default)
    {
        await _bpLock.WaitAsync(ct);
        try
        {
            return _fnBps
                .Where(e => _fnResult.ContainsKey(e.id))
                .Select(e => _fnResult[e.id])
                .ToList();
        }
        finally { _bpLock.Release(); }
    }

    /// <summary>Remove every breakpoint in every file (sending an empty set to the
    /// engine per file). Returns how many breakpoints were cleared.</summary>
    public async Task<int> ClearBreakpointsAsync(CancellationToken ct = default)
    {
        await _bpLock.WaitAsync(ct);
        try
        {
            int count = _bpsByFile.Values.Sum(l => l.Count) + _fnBps.Count;
            foreach (var path in _bpsByFile.Keys.ToList())
            {
                _bpsByFile[path].Clear();
                await ResendAsync(path, ct); // empty set => engine clears the file
            }
            _bpsByFile.Clear();
            _bpResult.Clear();

            if (_fnBps.Count > 0)
            {
                _fnBps.Clear();
                await ResendFunctionsAsync(ct); // empty set => engine clears function bps
            }
            _fnResult.Clear();
            return count;
        }
        finally { _bpLock.Release(); }
    }

    // Re-send the full desired set for a file and remap results to our stable ids.
    async Task ResendAsync(string path, CancellationToken ct)
    {
        var list = _bpsByFile[path];
        var reqs = list.Select(e => e.req).ToList();
        var results = await Engine.SetBreakpointsAsync(path, reqs, ct);
        for (int i = 0; i < list.Count && i < results.Count; i++)
            _bpResult[list[i].id] = (results[i].Verified, results[i].Line, path);
    }

    // Re-send the full desired function-breakpoint set and remap onto stable ids.
    async Task ResendFunctionsAsync(CancellationToken ct)
    {
        var reqs = _fnBps.Select(e => e.req).ToList();
        var results = await Engine.SetFunctionBreakpointsAsync(reqs, ct);
        for (int i = 0; i < _fnBps.Count && i < results.Count; i++)
            _fnResult[_fnBps[i].id] = results[i] with { Id = _fnBps[i].id };
    }

    // The exception filters the engine accepted last, kept so a restart can give them to the new
    // engine; null until the caller sets some. Guarded by _bpLock, like the breakpoint sets.
    IReadOnlyList<string>? _exceptionFilters;

    public async Task SetExceptionBreakpointsAsync(IReadOnlyList<string> filters, CancellationToken ct = default)
    {
        await _bpLock.WaitAsync(ct);
        try
        {
            await Engine.SetExceptionBreakpointsAsync(filters, ct);
            _exceptionFilters = [.. filters];
        }
        finally { _bpLock.Release(); }
    }

    // --- Execution control (wait-based) ---
    public Task<StopOutcome> ContinueAsync(int? threadId, TimeSpan timeout, CancellationToken ct = default)
        => ResumeAndWaitAsync(() => Engine.ContinueAsync(threadId, ct), timeout, ct);
    public Task<StopOutcome> StepAsync(StepKind kind, int? threadId, TimeSpan timeout, CancellationToken ct = default)
    {
        int tid = ResolveThread(threadId);
        return ResumeAndWaitAsync(() => Engine.StepAsync(kind, tid, ct), timeout, ct);
    }
    public Task PauseAsync(int? threadId, CancellationToken ct = default)
        => Engine.PauseAsync(threadId, ct);

    // --- Introspection (target must be stopped) ---
    public Task<IReadOnlyList<ThreadInfo>> GetThreadsAsync(CancellationToken ct = default)
    { EnsureStopped(); return Engine.GetThreadsAsync(ct); }
    // Frame ids and variables references reach the caller as this session's own numbers, valid at
    // the stop that issued them only (see StopHandles); the debugger's own numbers stay inside.

    public async Task<IReadOnlyList<StackFrame>> GetStackTraceAsync(int? threadId, int startFrame, int levels, CancellationToken ct = default)
    {
        EnsureStopped();
        var handles = CurrentHandles();
        var frames = await Engine.GetStackTraceAsync(ResolveThread(threadId), startFrame, levels, ct);
        return frames.Select(f => f with { Id = handles.Frames.Issue(f.Id) }).ToList();
    }

    public async Task<IReadOnlyList<Scope>> GetScopesAsync(int frameId, CancellationToken ct = default)
    {
        EnsureStopped();
        var handles = CurrentHandles();
        var scopes = await Engine.GetScopesAsync(handles.Frames.Resolve(frameId, this), ct);
        return scopes.Select(s => s with { VariablesReference = handles.Variables.Issue(s.VariablesReference) }).ToList();
    }

    /// <summary>One window of the children of a variablesReference, whichever backs it (ADR-0014).
    /// A debugger reference: the engine is asked for the window itself (start/count) plus one
    /// lookahead item, never for everything, so a huge collection costs one bounded request; the
    /// lookahead is what tells whether more exist. A heap reference: the heap reader reads the
    /// window at the stop the reference was issued at, off the request thread, with an exact total.</summary>
    public async Task<Page<Variable>> GetVariablesAsync(int variablesReference, int offset, int max, CancellationToken ct = default)
    {
        Paging.Validate(offset, max);
        EnsureStopped();
        StopHandles handles;
        long stopId;
        lock (_gate) { handles = _handles; stopId = StopId; }
        var target = handles.Variables.Resolve(variablesReference, this);

        if (target.Heap is HeapReference heap)
        {
            var reader = HeapReader ?? throw new InvalidOperationException(
                $"variablesReference {variablesReference} names an object on the heap, and this server has no heap reader to read it.");
            int pid = Pid;
            var page = await Task.Run(() => reader.ReadChildren(pid, stopId, heap, offset, max, ct), ct);
            var items = page.Items
                .Select(c => new Variable(c.Name, c.Value, c.Type, c.Children is { } r ? handles.Variables.Issue(r) : 0, c.Address))
                .ToList();
            return new Page<Variable>(items, page.Total, page.Truncated, page.NextOffset);
        }

        var fetched = await Engine.GetVariablesAsync(target.Engine, offset, max + 1, ct);
        var ours = fetched.Select(v => v with { VariablesReference = handles.Variables.Issue(v.VariablesReference) }).ToList();
        return Page<Variable>.FromLookahead(ours, offset, max);
    }

    /// <summary>The stop a heap read is about to read, captured while the target is verified stopped:
    /// its process, its id, and the issuer of references into that stop's handle map. A caller that
    /// names the stop its address comes from (<paramref name="expectedStopId"/>) is refused when that
    /// is not the current one. References issued after the target moved on go into the map of the stop
    /// that was read, which is no longer current, so they are refused when used.</summary>
    public HeapRead BeginHeapRead(long? expectedStopId = null)
    {
        EnsureStopped();
        StopHandles handles;
        long stopId;
        lock (_gate) { handles = _handles; stopId = StopId; }
        if (expectedStopId is long expected && expected != stopId)
            throw new InvalidOperationException(
                $"Stop {expected} is not the current stop of session '{Id}' (that is stop {stopId}): a heap address names a Task only at the stop it was read at. Call list_tasks or get_async_graph again.");
        return new HeapRead(Pid, stopId, handles.Variables);
    }

    /// <summary>See <see cref="BeginHeapRead"/>.</summary>
    public sealed class HeapRead
    {
        readonly VariableHandleMap _variables;
        internal HeapRead(int pid, long stopId, VariableHandleMap variables) { Pid = pid; StopId = stopId; _variables = variables; }
        public int Pid { get; }
        public long StopId { get; }
        /// <summary>A variablesReference for the Task at <paramref name="address"/>, at this stop.</summary>
        public int TaskReference(ulong address) => _variables.Issue(new HeapReference(HeapReferenceKind.Task, address));
    }

    public async Task<EvaluateResult> EvaluateAsync(string expression, int? frameId, string? context, CancellationToken ct = default)
    {
        EnsureStopped();
        var handles = CurrentHandles();
        int? engineFrame = frameId is int f ? handles.Frames.Resolve(f, this) : null;
        var result = await Engine.EvaluateAsync(expression, engineFrame, context, ct);
        return result with { VariablesReference = handles.Variables.Issue(result.VariablesReference) };
    }

    StopHandles CurrentHandles() { lock (_gate) return _handles; }

    /// <summary>
    /// The frame ids and variables references handed out at one stop. The debugger's own numbers
    /// are not safe to pass on: netcoredbg restarts variablesReference at 1 on every stop, so a
    /// reference kept from an earlier stop names a variable of the CURRENT stop once that stop has
    /// issued the same number, and the caller silently reads other values (measured on Windows with
    /// netcoredbg 3.2.0). So the caller gets numbers that are never reused in the server process,
    /// and each stop gets a fresh map: a number from an earlier stop, an earlier run or another
    /// session is not in it, and is refused instead of being read. A request that was already under
    /// way when the target moved on fills the map it started with, which is no longer the current one.
    /// </summary>
    sealed class StopHandles
    {
        public HandleMap Frames { get; } = new("frameId", zeroMeansNone: false,
            "frame ids are valid only at the stop that returned them; call get_callstack again");
        public VariableHandleMap Variables { get; } = new();
    }

    /// <summary>What a variablesReference resolves to: a debugger reference, or an object on the heap.</summary>
    internal readonly record struct VariableTarget(int Engine, HeapReference? Heap);

    /// <summary>The variablesReferences handed out at one stop, over both backers (ADR-0014): the
    /// debugger's own numbers, and objects on the heap. Each gets one number of ours, the same one each
    /// time it comes back at this stop; numbers are never reused in the server process.</summary>
    internal sealed class VariableHandleMap
    {
        readonly HandleMap _engine = new("variablesReference", zeroMeansNone: true,
            "references are valid only at the stop that returned them; call get_scopes again (or get_variables on the parent)");
        readonly object _lock = new();
        readonly Dictionary<int, HeapReference> _heap = new();
        readonly Dictionary<HeapReference, int> _heapToOurs = new();

        public int Issue(int engine) => _engine.Issue(engine);

        public int Issue(HeapReference heap)
        {
            lock (_lock)
            {
                if (_heapToOurs.TryGetValue(heap, out int ours)) return ours;
                ours = Interlocked.Increment(ref s_lastHandle);
                _heapToOurs[heap] = ours;
                _heap[ours] = heap;
                return ours;
            }
        }

        /// <exception cref="ArgumentException"><paramref name="ours"/> was not issued at this stop.</exception>
        public VariableTarget Resolve(int ours, Session session)
        {
            lock (_lock)
                if (_heap.TryGetValue(ours, out var heap)) return new VariableTarget(0, heap);
            return new VariableTarget(_engine.Resolve(ours, session), null);
        }
    }

    sealed class HandleMap(string name, bool zeroMeansNone, string hint)
    {
        readonly object _lock = new();
        readonly Dictionary<int, int> _toEngine = new();
        readonly Dictionary<int, int> _toOurs = new();

        /// <summary>Our number for one of the debugger's, the same one each time it comes back at this
        /// stop. A variablesReference of 0 means "no children" in DAP and is passed through.</summary>
        public int Issue(int engine)
        {
            if (zeroMeansNone && engine == 0) return 0;
            lock (_lock)
            {
                if (_toOurs.TryGetValue(engine, out int ours)) return ours;
                ours = Interlocked.Increment(ref s_lastHandle);
                _toOurs[engine] = ours;
                _toEngine[ours] = engine;
                return ours;
            }
        }

        /// <exception cref="ArgumentException"><paramref name="ours"/> was not issued at this stop.</exception>
        public int Resolve(int ours, Session session)
        {
            // Not a stale number: the debugger said there is nothing behind it, and asking again
            // would get 0 again. The debugger does not say why (no children, or none it can show).
            if (zeroMeansNone && ours == 0)
                throw new ArgumentException(
                    $"{name} 0 means the debugger reports nothing to expand there (no children for that scope or value); there is nothing to read with it.");
            lock (_lock)
                if (_toEngine.TryGetValue(ours, out int engine)) return engine;
            throw new ArgumentException(
                $"{name} {ours} was not returned at the current stop of session '{session.Id}' (stop {session.StopId}): {hint}.");
        }
    }

    public Task<ExceptionInfo?> GetExceptionInfoAsync(int? threadId, CancellationToken ct = default)
    { EnsureStopped(); return Engine.GetExceptionInfoAsync(ResolveThread(threadId), ct); }

    /// <summary>The thread an operation applies to: the one given, else the thread of the last stop.</summary>
    /// <exception cref="InvalidOperationException">No thread was given and the session has not stopped yet.</exception>
    public int ResolveThread(int? threadId)
        => threadId ?? LastStop?.ThreadId
            ?? throw new InvalidOperationException($"Session '{Id}' has no current thread (it has not stopped yet); pass threadId.");

    /// <summary>Restart the debuggee in place, keeping the same session id and
    /// breakpoint set. Terminates the current engine, swaps in <paramref name="newEngine"/>
    /// (a DAP engine is single-use — the netcoredbg handshake cannot be replayed),
    /// relaunches with <paramref name="req"/>, then re-applies all breakpoints and the exception
    /// filters.</summary>
    /// <remarks>If the relaunch fails, the new engine is torn down and the session is left
    /// Exited — no process, but its id, launch request and breakpoints kept — so the
    /// caller can fix the cause and restart again, or discard it with debug_stop. The
    /// exception says so.</remarks>
    public async Task RestartAsync(LaunchRequest req, IDebugEngine newEngine, CancellationToken ct = default)
    {
        var old = Engine;
        int oldPid = old.Pid;
        // Ending the old run on purpose is not an event anyone should hear: stop listening first.
        Unsubscribe(old);
        // Restart only exists for launched sessions, whose debuggee this server owns.
        try { await old.TerminateAsync(terminateDebuggee: true, ct); } catch { /* may already be gone */ }
        try { await old.DisposeAsync(); } catch { /* best effort */ }
        RaiseDebuggeeEnded(oldPid);

        Engine = newEngine;
        Subscribe(newEngine);

        // Invalidate any per-stop handles and abandon a pending waiter from the old run.
        lock (_gate)
        {
            StopId = NextStopId(); LastStop = null; _handles = new(); _exitCode = null; _exitUnreported = false; _faultMessage = null; _applied = null;
            TakeWaiterLocked()?.TrySetResult(new StopOutcome(SessionState.Exited, null));
        }
        _output.Clear();
        Interlocked.Exchange(ref _lastOutputTicks, 0);

        try
        {
            await newEngine.LaunchAsync(req, ct);
            LaunchInfo = req;
            await ReapplyAllBreakpointsAsync(ct);
        }
        catch (Exception ex)
        {
            Unsubscribe(newEngine);
            int newPid = newEngine.Pid;
            try { await newEngine.TerminateAsync(terminateDebuggee: true, CancellationToken.None); } catch { /* best effort */ }
            try { await newEngine.DisposeAsync(); } catch { /* best effort */ }
            // No event reaches the session from an engine it stopped listening to: record the end.
            lock (_gate) _applied = SessionState.Exited;
            RaiseDebuggeeEnded(newPid);
            if (ex is OperationCanceledException) throw;
            throw new InvalidOperationException(
                $"Restart of session '{Id}' failed: {ex.Message} The previous process was terminated and the new one did not start, " +
                "so the session is now Exited; it keeps its breakpoints. Fix the cause and call restart_debugging again, or end it with debug_stop.", ex);
        }
    }

    // Re-send the exception filters and the desired breakpoint set for every file to the current
    // engine (used after an engine swap on restart). Results remap onto the stable ids.
    async Task ReapplyAllBreakpointsAsync(CancellationToken ct)
    {
        await _bpLock.WaitAsync(ct);
        try
        {
            if (_exceptionFilters is not null)
                await Engine.SetExceptionBreakpointsAsync(_exceptionFilters, ct);
            foreach (var path in _bpsByFile.Keys.ToList())
                await ResendAsync(path, ct);
            if (_fnBps.Count > 0)
                await ResendFunctionsAsync(ct);
        }
        finally { _bpLock.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (OwnedResource is not null)
        {
            try { await OwnedResource.DisposeAsync(); } catch { /* best effort */ }
        }
        int pid = Pid;
        try { await Engine.DisposeAsync(); }
        finally { RaiseDebuggeeEnded(pid); }
    }
}

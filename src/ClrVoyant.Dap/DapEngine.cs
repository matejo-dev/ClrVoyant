using System.Text.Json;
using ClrVoyant.Core;

namespace ClrVoyant.Dap;

/// <summary>
/// <see cref="IDebugEngine"/> backed by netcoredbg over DAP. Phase 1 implements
/// the lifecycle (launch / attach / terminate) and surfaces stop/exit events;
/// breakpoints, execution control and introspection are layered on in later
/// phases via the underlying <see cref="DapClient"/>.
/// </summary>
public sealed class DapEngine : IDebugEngine
{
    readonly DapClient _client;
    readonly TaskCompletionSource<int> _processStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // Latest verified state per breakpoint id, updated by the async 'breakpoint' event.
    readonly System.Collections.Concurrent.ConcurrentDictionary<int, bool> _bpVerified = new();
    // Completed (and replaced) on every 'breakpoint' event, so waiters wake on change.
    TaskCompletionSource _bpChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    int _pid;
    int _lastThreadId;
    // The session's end is decided under _endGate, so it is reported once and in order: an end
    // the debugger reported, an end only the watcher saw (#50), or a lost debugger.
    // Exited, LateExitCode and Faulted are raised under it, so their handlers must return
    // promptly and never wait on another thread that needs this engine. Today's do: Session
    // takes only its own short lock, completes a waiter that continues asynchronously, writes to
    // an unbounded channel and evicts a heap snapshot on the thread pool.
    readonly object _endGate = new();
    int _exitRaised;
    int _faultRaised;
    bool _endedUnreported;
    bool _lateCodeRaised;
    readonly CancellationTokenSource _watch = new();
    // Set once we end the session ourselves (terminate/dispose): the adapter going away
    // after that is the expected outcome, not a lost connection.
    volatile bool _ending;
    volatile SessionState _state = SessionState.Starting;
    // The program this engine launched (never one it attached to): set when netcoredbg reports
    // it, with its start time, so a recycled pid is never mistaken for it. See EndLaunchedProgram.
    bool _launching;
    // Written on the DAP reader thread and read at dispose: a reference in a volatile field, so a
    // dispose that races the launch reads either nothing or the whole identity.
    volatile LaunchedProgram? _program;
    sealed record LaunchedProgram(int Pid, DateTime StartTime);

    public int Pid => _pid;

    // A dead adapter means a dead session: report Faulted rather than a stale
    // Running/Stopped, unless the debuggee had already ended normally.
    public SessionState State => _client.IsClosed && _state != SessionState.Exited ? SessionState.Faulted : _state;

    public event Action<StopLocation>? Stopped;
    public event Action<DebuggeeExit>? Exited;
    public event Action<int>? LateExitCode;
    public event Action<string>? Faulted;
    public event Action<DebugOutput>? Output;

    public DapEngine(string netcoredbgPath) : this(new DapClient(netcoredbgPath)) { }

    /// <summary>Engine over an existing client (the seam in-process tests use). The
    /// engine owns the client and disposes it.</summary>
    public DapEngine(DapClient client)
    {
        _client = client;
        _client.ProcessStarted += pid =>
        {
            _pid = pid;
            if (_launching) _program = IdentifyLaunchedProgram(pid);
            _processStarted.TrySetResult(pid);
        };
        _client.Stopped += body =>
        {
            _state = SessionState.Stopped;
            if (body.TryGetProperty("threadId", out var t)) _lastThreadId = t.GetInt32();
            Stopped?.Invoke(ToStopLocation(body));
        };
        // netcoredbg reports 'exited' (with the exit code) and then 'terminated' (without
        // one). The session must hear about the end once, so whichever comes first raises
        // Exited; the code is only known from 'exited', which precedes 'terminated'.
        _client.ExitedEvent += body =>
            OnEnded(body.ValueKind == JsonValueKind.Object
                && body.TryGetProperty("exitCode", out var code)
                && code.ValueKind == JsonValueKind.Number
                && code.TryGetInt32(out int exitCode) ? exitCode : null, ExitSource.Debugger);
        _client.TerminatedEvent += _ => OnEnded(null, ExitSource.Debugger);
        // A dead adapter before the debuggee's end was reported leaves the session in an
        // unknown state; say so, so a waiting resume does not sit out its whole timeout.
        _client.ConnectionClosed += cause =>
        {
            lock (_endGate)
            {
                if (_ending || _exitRaised == 1 || _faultRaised == 1) return;
                _faultRaised = 1;
                Faulted?.Invoke(cause.Message);
            }
        };
        _client.Output += (category, text) => Output?.Invoke(new DebugOutput(category, text));
        _client.BreakpointChanged += body =>
        {
            // DAP 'breakpoint' event body is { reason, breakpoint: { id, verified, ... } }.
            if (body.TryGetProperty("breakpoint", out var bp)
                && bp.TryGetProperty("id", out var id)
                && bp.TryGetProperty("verified", out var v))
            {
                _bpVerified[id.GetInt32()] = v.GetBoolean();
                Interlocked.Exchange(ref _bpChanged, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously))
                    .TrySetResult();
            }
        };
    }

    void OnEnded(int? exitCode, ExitSource source)
    {
        lock (_endGate)
        {
            if (_exitRaised == 0)
            {
                // An end only the watcher saw is not news once the session is being ended on
                // purpose or has already lost its debugger.
                if (source == ExitSource.ProcessWatch && (_ending || _faultRaised == 1)) return;
                _state = SessionState.Exited;
                _exitRaised = 1;
                _endedUnreported = source == ExitSource.ProcessWatch;
                Exited?.Invoke(new DebuggeeExit(exitCode, source));
            }
            else
            {
                _state = SessionState.Exited;
                // netcoredbg reported, after all, the end the watcher had already reported: keep its
                // exit code, without a second end.
                if (source == ExitSource.Debugger && exitCode is int code && _endedUnreported && !_lateCodeRaised)
                {
                    _lateCodeRaised = true;
                    LateExitCode?.Invoke(code);
                }
            }
        }
    }

    // netcoredbg can fail to report a debuggee's end at all: with .NET 10 hosted in it, ICorDebug
    // can wait forever on a debuggee that died while one of its events was being dispatched (#50).
    // So the engine also watches the process itself.
    static readonly TimeSpan WatchInterval = TimeSpan.FromMilliseconds(500);
    // How long netcoredbg gets to report an end the operating system already shows, before the
    // engine reports it without an exit code. netcoredbg normally reports within tens of
    // milliseconds (about 25 ms measured on linux-arm64); 2 s leaves a slow machine ample room, so
    // an end it does report still comes with its exit code. A fixed property of the guard, not a knob.
    static readonly TimeSpan UnreportedExitGrace = TimeSpan.FromSeconds(2);

    void StartWatching()
    {
        var debuggee = DebuggeeProcess.Open(_pid);
        if (debuggee is null) return; // cannot be watched: the debugger alone reports the end
        _ = WatchAsync(debuggee, _watch.Token);
    }

    async Task WatchAsync(DebuggeeProcess debuggee, CancellationToken ct)
    {
        using (debuggee)
        {
            try
            {
                while (Volatile.Read(ref _exitRaised) == 0 && !debuggee.HasEnded())
                    await Task.Delay(WatchInterval, ct);
                if (Volatile.Read(ref _exitRaised) == 1) return;
                await Task.Delay(UnreportedExitGrace, ct);
                OnEnded(null, ExitSource.ProcessWatch);
            }
            catch (OperationCanceledException) { /* the session ended first */ }
        }
    }

    static StopLocation ToStopLocation(JsonElement body)
    {
        string? reason = body.TryGetProperty("reason", out var r) ? r.GetString() : null;
        int? thread = body.TryGetProperty("threadId", out var t) ? t.GetInt32() : null;
        // file/line are resolved via a stackTrace request in a later phase.
        return new StopLocation(null, null, reason, thread);
    }

    // How long we wait for netcoredbg to become ready / answer a launch/attach
    // before giving up rather than hanging forever.
    static readonly TimeSpan ReadyTimeout = TimeSpan.FromSeconds(15);

    /// <summary>The start of the error for a launch netcoredbg abandoned because the program's
    /// runtime did not reach the debugger in time (see <see cref="LaunchAsync"/>).</summary>
    public const string StartupTimeoutMessage = "netcoredbg started the program, but no .NET runtime in it reached the debugger within 5 s";

    /// <exception cref="FileNotFoundException">The program does not exist; nothing was started.</exception>
    /// <exception cref="LaunchAbandonedException">netcoredbg abandoned the launch after its 5 s
    /// startup wait (<see cref="StartupTimeoutMessage"/>).</exception>
    public async Task LaunchAsync(LaunchRequest request, CancellationToken ct = default)
    {
        string program = Path.GetFullPath(request.Program);
        // netcoredbg accepts a program that does not exist: the launch is reported as successful and the
        // session as Running (measured with 3.2.0 on Windows).
        if (!File.Exists(program))
            throw new FileNotFoundException(
                $"The program '{program}' does not exist; nothing was launched. Pass the path to the built .dll (build the project first; it is usually under bin/<configuration>/<target framework>/).",
                program);
        _launching = true;
        _client.Start();
        await _client.RequestAsync("initialize", InitArgs(), ct);
        // The launch response may legitimately arrive only after configurationDone
        // (DAP ordering), so we don't await it inline — but we KEEP the task so a
        // rejection surfaces with netcoredbg's real message instead of being lost.
        var launchArgs = new Dictionary<string, object>
        {
            ["request"] = "launch",
            ["type"] = "coreclr",
            ["program"] = program,
            ["args"] = request.Args ?? Array.Empty<string>(),
            ["cwd"] = request.Cwd ?? Path.GetDirectoryName(program)!,
            ["stopAtEntry"] = request.StopAtEntry,
            ["justMyCode"] = false,
        };
        // netcoredbg reads the debuggee environment from 'env' as a name -> value map; it
        // is merged over the environment the debuggee inherits.
        if (request.Env is { Count: > 0 } env) launchArgs["env"] = new Dictionary<string, string>(env);
        // No request timeout: this response is bounded by ReadyTimeout below instead.
        var launch = Observed(_client.RequestAsync("launch", launchArgs, ct, Timeout.InfiniteTimeSpan));
        await WaitReadyOrThrowAsync(launch, ct);
        // configurationDone is where netcoredbg starts the program. It then gives the program's runtime
        // a fixed 5000 ms (startupWaitTimeout, not configurable in 3.1.3 or 3.2.0) to start and reach
        // the debugger, and answers a bare E_FAIL when that runs out. Measured: a file that is not a .NET
        // program fails that way after about 5 s. Seen on CI runners: launches of a runtime not yet
        // started on that machine (net8.0, net9.0) failing that way after 5 s, and passing on a rerun.
        // Measured on windows-latest (#61): the 5 s also cover netcoredbg starting its own copy of the
        // program's runtime (ManagedCallback::CreateProcess -> Interop::Init) before it reports the
        // process attached, and a first start of a runtime reads its files from disk page by page.
        try { await _client.RequestAsync("configurationDone", null, ct); }
        catch (DapException ex) when (ex.AdapterMessage?.EndsWith("0x80004005", StringComparison.Ordinal) == true)
        {
            throw new LaunchAbandonedException(
                $"{StartupTimeoutMessage}, netcoredbg's fixed limit, so it abandoned the launch ({ex.AdapterMessage}). " +
                $"Either '{program}' is not a .NET program the debugger can run (a .dll built for .NET 8, 9 or 10), " +
                "or its runtime started too slowly: a runtime's first start on a machine with a slow or busy disk can take longer.", ex);
        }
        await ObserveStartAsync(launch, ct);
        await WaitProcessAsync(ct);
        StartWatching();
        if (_state == SessionState.Starting) _state = SessionState.Running;
    }

    public async Task AttachAsync(int pid, CancellationToken ct = default)
    {
        _pid = pid;
        _client.Start();
        await _client.RequestAsync("initialize", InitArgs(), ct);
        await WaitOutStartupAsync(pid, ct);
        var attach = Observed(_client.RequestAsync("attach", new { request = "attach", type = "coreclr", processId = pid },
            ct, Timeout.InfiniteTimeSpan)); // bounded by ReadyTimeout, as for launch
        await WaitReadyOrThrowAsync(attach, ct);
        _attachPending = true;
        try { await _client.RequestAsync("configurationDone", null, ct); }
        catch (DapException ex) when (ex.AdapterMessage?.EndsWith("0x80004005", StringComparison.Ordinal) == true)
        {
            // netcoredbg's fixed 5 s startup limit applies here too. It answers this when the limit runs
            // out, but does not give up: it goes on attaching, and the session then works as any other
            // (#81). So the answer is only "not yet".
            bool attached = await AttachCompletedAsync(ct);
            _attachPending = false; // waited for already: ending the session must not wait again
            if (!attached)
                throw new TimeoutException(
                    $"netcoredbg did not finish attaching to process {pid}: its own 5 s limit ran out ({ex.AdapterMessage}), and " +
                    $"it was still not attached when the wait for it ended (up to {LateAttachLimit.TotalSeconds:0}s more). " +
                    "Check that the process still runs and responds: it can be left frozen, and then only a restart brings it back.", ex);
        }
        catch (DapException) { _attachPending = false; throw; } // refused: nothing is still attaching
        _attachPending = false;
        await ObserveStartAsync(attach, ct);
        StartWatching();
        if (_state == SessionState.Starting) _state = SessionState.Running;
    }

    // True from the moment netcoredbg is told to attach until the attach is known to have completed or
    // to have been refused. A disconnect sent in between freezes the target for good: its runtime is
    // already held by the debugger, but netcoredbg does not count itself attached yet, so it skips the
    // detach that would release it (3.1.3 and 3.2.0, ManagedDebuggerHelpers::DetachFromProcess).
    volatile bool _attachPending;

    // How old a process must be before it is attached to (#86). An attach that meets the target's runtime
    // while it is still starting can leave the target frozen for good, with netcoredbg stuck too, so
    // nothing done afterwards releases it. Measured on Linux x64 with .NET 10 (3.1.3): 9 of 3636
    // attaches within 150 ms of the start froze it, none of 1694 at about 1.5 s.
    // NOTE: age stands in for "the runtime has started", which nothing outside the process says. On a
    // machine slow enough to need longer than this to start a runtime, the freeze is still possible.
    internal TimeSpan StartupAge { get; init; } = TimeSpan.FromSeconds(1.5);

    async Task WaitOutStartupAsync(int pid, CancellationToken ct)
    {
        if (DebuggeeProcess.AgeOf(pid) is not { } age || age >= StartupAge) return;
        // A clock set back can make the age negative: never wait longer than the whole margin.
        await Task.Delay(age > TimeSpan.Zero ? StartupAge - age : StartupAge, ct);
    }

    // How much longer than its own 5 s netcoredbg gets to complete an attach. In the starved runs of
    // #81 the whole call took 9 to 17 s; 30 s leaves room and stays below a client's usual 60 s.
    internal TimeSpan LateAttachLimit { get; init; } = TimeSpan.FromSeconds(30);
    static readonly TimeSpan LateAttachPoll = TimeSpan.FromMilliseconds(100);

    /// <summary>Wait until netcoredbg has completed an attach it is still working on. No event says
    /// so; it refuses <c>threads</c> until then and answers it from then on. False when the target
    /// ended, the adapter went away or <see cref="LateAttachLimit"/> ran out first.</summary>
    async Task<bool> AttachCompletedAsync(CancellationToken ct)
    {
        using var target = DebuggeeProcess.Open(_pid);
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (waited.Elapsed < LateAttachLimit && target?.HasEnded() != true)
        {
            try
            {
                await _client.RequestAsync("threads", null, ct, LateAttachLimit);
                return true;
            }
            catch (DapException) { await Task.Delay(LateAttachPoll, ct); } // not attached yet
            catch (Exception e) when (e is TimeoutException or IOException) { return false; }
        }
        return false;
    }

    // A launch/attach task is awaited only on the happy path; make sure a late failure
    // (e.g. the connection closing while it is still pending) is never left unobserved.
    static Task<JsonElement> Observed(Task<JsonElement> t)
    {
        _ = t.ContinueWith(static x => _ = x.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return t;
    }

    /// <summary>
    /// Wait until netcoredbg signals it is ready for <c>configurationDone</c> (the DAP
    /// <c>initialized</c> event). The launch/attach request is in flight: if it is
    /// REJECTED first — e.g. attach denied because another debugger (Visual Studio)
    /// already owns the process — that rejection lands here and we rethrow it so the
    /// caller sees netcoredbg's actual reason instead of an unobserved exception and a
    /// hang on an <c>initialized</c> event that will never come.
    /// </summary>
    async Task WaitReadyOrThrowAsync(Task<JsonElement> launchOrAttach, CancellationToken ct)
    {
        var initialized = _client.WaitInitializedAsync();
        var timeout = Task.Delay(ReadyTimeout, ct);
        var first = await Task.WhenAny(initialized, launchOrAttach, timeout);
        ct.ThrowIfCancellationRequested();
        if (first != timeout && first.IsFaulted)
            await first; // rethrows the DapException carrying netcoredbg's message, or the closed-connection error
        if (first == timeout)
            throw new TimeoutException($"netcoredbg did not become ready within {ReadyTimeout.TotalSeconds:0}s.");
        // Attach/launch may have answered (successfully) before 'initialized'; make
        // sure we still have the green light for configurationDone.
        if (!initialized.IsCompleted && await Task.WhenAny(initialized, timeout) == timeout)
            throw new TimeoutException($"netcoredbg did not become ready within {ReadyTimeout.TotalSeconds:0}s.");
        await initialized;
    }

    /// <summary>
    /// After configurationDone, observe the launch/attach response so a failure that
    /// is only reported at this late stage is surfaced. If the response succeeds it is
    /// consumed; if the adapter keeps it pending we attach a guard so an eventual
    /// failure never escapes as an unobserved task exception.
    /// </summary>
    static async Task ObserveStartAsync(Task<JsonElement> launchOrAttach, CancellationToken ct)
    {
        var first = await Task.WhenAny(launchOrAttach, Task.Delay(ReadyTimeout, ct));
        ct.ThrowIfCancellationRequested();
        if (first == launchOrAttach)
            await launchOrAttach; // rethrows if the start ultimately failed
        else
            _ = launchOrAttach.ContinueWith(static t => _ = t.Exception,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
    }

    static object InitArgs() => new
    {
        clientID = "clrvoyant",
        adapterID = "coreclr",
        linesStartAt1 = true,
        columnsStartAt1 = true,
        pathFormat = "path",
        supportsRunInTerminalRequest = false,
    };

    async Task WaitProcessAsync(CancellationToken ct)
    {
        // Resolve the target PID, but don't hang forever if no 'process' event.
        await Task.WhenAny(_processStarted.Task, Task.Delay(TimeSpan.FromSeconds(15), ct));
        ct.ThrowIfCancellationRequested();
    }

    // Bound for the disconnect round trip: it is answered quickly by a healthy adapter,
    // and a session being torn down must never hang on a dead or wedged one.
    static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(5);

    public async Task TerminateAsync(bool terminateDebuggee, CancellationToken ct = default)
    {
        _ending = true;
        _watch.Cancel();
        if (terminateDebuggee && _launching && _pid == 0)
        {
            // netcoredbg started the program, but its runtime never reached the debugger (the launch
            // was abandoned at netcoredbg's startup limit, or failed earlier). netcoredbg does not know
            // that process: a disconnect would not end it, netcoredbg would exit, and then nothing
            // would lead to it any more (#60). End netcoredbg's tree now, while it still does.
            _client.KillAdapterTree();
        }
        else
        {
            // An attach cut short (the caller cancelled it) must complete before it can be undone.
            if (_attachPending)
                try { await AttachCompletedAsync(ct); } catch (OperationCanceledException) { /* disconnect anyway */ }
            try { await _client.RequestAsync("disconnect", new { terminateDebuggee }, ct, DisconnectTimeout); }
            catch { /* adapter already gone, wedged, or cancelled: the caller disposes the engine, which kills it */ }
        }
        // Whatever the adapter did, the session is over: report it once (the code, if
        // netcoredbg sent 'exited' during the disconnect, was already reported). An end reported
        // only here is this server's doing, not one the debugger failed to report.
        OnEnded(null, ExitSource.SessionEnd);
    }

    // --- Breakpoints ---
    public async Task<IReadOnlyList<Breakpoint>> SetBreakpointsAsync(string file, IReadOnlyList<BreakpointRequest> breakpoints, CancellationToken ct = default)
    {
        string path = Path.GetFullPath(file);
        var bps = breakpoints.Select(b =>
        {
            var d = new Dictionary<string, object> { ["line"] = b.Line };
            if (b.Condition is not null) d["condition"] = b.Condition;
            return d;
        }).ToArray();

        var resp = await _client.RequestAsync("setBreakpoints", new { source = new { path }, breakpoints = bps }, ct);
        var result = new List<Breakpoint>();
        int i = 0;
        foreach (var e in resp.GetProperty("body").GetProperty("breakpoints").EnumerateArray())
        {
            int id = e.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;
            bool verified = e.TryGetProperty("verified", out var v) && v.GetBoolean();
            int line = e.TryGetProperty("line", out var ln) ? ln.GetInt32() : breakpoints[i].Line;
            if (id != 0) _bpVerified.AddOrUpdate(id, verified, (_, known) => known || verified);
            result.Add(new Breakpoint(id, verified, path, line));
            i++;
        }

        await ApplyLateVerificationAsync(result, b => b.Id, b => b.Verified, (b, v) => b with { Verified = v }, ct);
        return result;
    }

    public async Task<IReadOnlyList<FunctionBreakpoint>> SetFunctionBreakpointsAsync(IReadOnlyList<FunctionBreakpointRequest> breakpoints, CancellationToken ct = default)
    {
        var bps = breakpoints.Select(b =>
        {
            var d = new Dictionary<string, object> { ["name"] = b.FunctionName };
            if (b.Condition is not null) d["condition"] = b.Condition;
            return d;
        }).ToArray();

        var resp = await _client.RequestAsync("setFunctionBreakpoints", new { breakpoints = bps }, ct);
        var result = new List<FunctionBreakpoint>();
        int i = 0;
        foreach (var e in resp.GetProperty("body").GetProperty("breakpoints").EnumerateArray())
        {
            int id = e.TryGetProperty("id", out var idEl) ? idEl.GetInt32() : 0;
            bool verified = e.TryGetProperty("verified", out var v) && v.GetBoolean();
            string? file = e.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.Object && src.TryGetProperty("path", out var p)
                ? p.GetString() : null;
            int? line = e.TryGetProperty("line", out var ln) && ln.GetInt32() > 0 ? ln.GetInt32() : null;
            if (id != 0) _bpVerified.AddOrUpdate(id, verified, (_, known) => known || verified);
            result.Add(new FunctionBreakpoint(id, verified, breakpoints[i].FunctionName, file, line));
            i++;
        }

        await ApplyLateVerificationAsync(result, b => b.Id, b => b.Verified, (b, v) => b with { Verified = v }, ct);
        return result;
    }

    // How long to wait for netcoredbg to bind breakpoints it reported as unverified.
    static readonly TimeSpan BreakpointBindTimeout = TimeSpan.FromMilliseconds(600);

    /// <summary>
    /// netcoredbg often answers setBreakpoints/setFunctionBreakpoints with
    /// verified=false and binds asynchronously, announcing it in a 'breakpoint' event.
    /// Wait (event-driven, bounded by <see cref="BreakpointBindTimeout"/>) for the flip so
    /// the reported state is accurate, then fold it into <paramref name="items"/>.
    /// </summary>
    async Task ApplyLateVerificationAsync<T>(List<T> items, Func<T, int> idOf, Func<T, bool> verifiedOf,
        Func<T, bool, T> withVerified, CancellationToken ct)
    {
        var pending = items.Where(i => !verifiedOf(i) && idOf(i) != 0).Select(idOf).ToList();
        if (pending.Count == 0) return;

        using var window = CancellationTokenSource.CreateLinkedTokenSource(ct);
        window.CancelAfter(BreakpointBindTimeout);
        try
        {
            while (true)
            {
                // Take the signal BEFORE checking state, so an event in between is not missed.
                var changed = Volatile.Read(ref _bpChanged).Task;
                if (pending.All(IsVerified)) break;
                await changed.WaitAsync(window.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* bind window over */ }

        for (int k = 0; k < items.Count; k++)
            if (!verifiedOf(items[k]) && IsVerified(idOf(items[k])))
                items[k] = withVerified(items[k], true);
    }

    bool IsVerified(int id) => _bpVerified.TryGetValue(id, out var v) && v;

    public Task SetExceptionBreakpointsAsync(IReadOnlyList<string> filters, CancellationToken ct = default)
        => _client.RequestAsync("setExceptionBreakpoints", new { filters = filters.ToArray() }, ct);

    // --- Execution control (send only) ---
    public Task ContinueAsync(int? threadId, CancellationToken ct = default)
        => ResumeAsync("continue", new { threadId = threadId ?? _lastThreadId }, ct);

    public Task StepAsync(StepKind kind, int threadId, CancellationToken ct = default)
    {
        string command = kind switch
        {
            StepKind.Over => "next",
            StepKind.Into => "stepIn",
            StepKind.Out => "stepOut",
            _ => "next",
        };
        return ResumeAsync(command, new { threadId }, ct);
    }

    // The target counts as running from the moment the command is sent (its 'stopped' event
    // can beat the response). If the command is rejected the target did not move: put the
    // state back, unless a stop event already replaced it.
    async Task ResumeAsync(string command, object args, CancellationToken ct)
    {
        var before = _state;
        _state = SessionState.Running;
        try { await _client.RequestAsync(command, args, ct); }
        catch
        {
            if (_state == SessionState.Running) _state = before;
            throw;
        }
    }

    /// <summary>
    /// Pause the whole process. netcoredbg stops every thread whatever thread it is given, but it
    /// needs one that is a live thread of the target, to report the stop on: for any other id it
    /// stops the process, finds no such thread, resumes it and answers a bare E_FAIL, "0x80004005"
    /// (read in netcoredbg 3.1.3 and 3.2.0, CallbacksQueue::Pause). A thread seen at an earlier stop
    /// may be gone since (an idle thread-pool thread retires), so the thread is checked against the
    /// list netcoredbg holds now, which it also gives while the target runs: the thread of the last
    /// stop if it is still there, else the first one listed.
    /// </summary>
    /// <exception cref="InvalidOperationException">The thread asked for is not a thread of the
    /// target now, the debugger lists none, or it refused the pause. The message says what to try.</exception>
    public async Task PauseAsync(int? threadId, CancellationToken ct = default)
    {
        IReadOnlyList<ThreadInfo>? live = null;
        try { live = await GetThreadsAsync(ct); }
        catch (DapException) { /* not listed: fall back to the thread we were given or saw last */ }

        int tid;
        if (live is null)
            tid = threadId ?? _lastThreadId;
        else if (threadId is int asked)
        {
            if (!live.Any(t => t.Id == asked))
                throw new InvalidOperationException(live.Count == 0
                    ? $"Thread {asked} is not a thread of the target now, and the debugger lists no thread at all; nothing was paused. Check debug_status: the process may be exiting."
                    : $"Thread {asked} is not a thread of the target now (it may have exited since it was seen); nothing was paused. Omit threadId to pause on a live thread (the whole process stops either way), or pass one of: {string.Join(", ", live.Select(t => t.Id))}.");
            tid = asked;
        }
        else if (live.Count == 0)
            throw new InvalidOperationException(
                "The debugger lists no thread in the target, so there is none to pause on; nothing was paused. Check debug_status: the process may be exiting.");
        else
            tid = live.Any(t => t.Id == _lastThreadId) ? _lastThreadId : live[0].Id;

        try { await _client.RequestAsync("pause", new { threadId = tid }, ct); }
        catch (DapException ex)
        {
            throw new InvalidOperationException(
                $"The debugger refused to pause on thread {tid} ({ex.Message}); the target was not paused. " +
                "netcoredbg answers this way when that thread has just exited or when it cannot stop the process. " +
                "Call pause again without threadId; if it keeps failing, set a breakpoint in code the target runs and use wait_for_any_stop.", ex);
        }
    }

    // --- Introspection ---
    public async Task<IReadOnlyList<ThreadInfo>> GetThreadsAsync(CancellationToken ct = default)
    {
        var resp = await _client.RequestAsync("threads", null, ct);
        var list = new List<ThreadInfo>();
        foreach (var t in resp.GetProperty("body").GetProperty("threads").EnumerateArray())
            list.Add(new ThreadInfo(t.GetProperty("id").GetInt32(), t.TryGetProperty("name", out var n) ? n.GetString() ?? "" : ""));
        return list;
    }

    public async Task<IReadOnlyList<StackFrame>> GetStackTraceAsync(int threadId, int startFrame, int levels, CancellationToken ct = default)
    {
        var resp = await _client.RequestAsync("stackTrace", new { threadId, startFrame, levels }, ct);
        var list = new List<StackFrame>();
        foreach (var f in resp.GetProperty("body").GetProperty("stackFrames").EnumerateArray())
        {
            string? file = f.TryGetProperty("source", out var src) && src.ValueKind == JsonValueKind.Object && src.TryGetProperty("path", out var p)
                ? p.GetString() : null;
            int? line = f.TryGetProperty("line", out var ln) && ln.GetInt32() > 0 ? ln.GetInt32() : null;
            list.Add(new StackFrame(f.GetProperty("id").GetInt32(), f.GetProperty("name").GetString() ?? "?", file, line));
        }
        return list;
    }

    public async Task<IReadOnlyList<Scope>> GetScopesAsync(int frameId, CancellationToken ct = default)
    {
        var resp = await _client.RequestAsync("scopes", new { frameId }, ct);
        var list = new List<Scope>();
        foreach (var s in resp.GetProperty("body").GetProperty("scopes").EnumerateArray())
            list.Add(new Scope(s.GetProperty("name").GetString() ?? "?", s.GetProperty("variablesReference").GetInt32()));
        return list;
    }

    public async Task<IReadOnlyList<Variable>> GetVariablesAsync(int variablesReference, int start, int count, CancellationToken ct = default)
    {
        // DAP pages server-side with start/count; both are omitted when 0 (the defaults: from the first, all).
        var args = new Dictionary<string, object> { ["variablesReference"] = variablesReference };
        if (start > 0) args["start"] = start;
        if (count > 0) args["count"] = count;
        var resp = await _client.RequestAsync("variables", args, ct);
        var list = new List<Variable>();
        foreach (var v in resp.GetProperty("body").GetProperty("variables").EnumerateArray())
            list.Add(new Variable(
                v.GetProperty("name").GetString() ?? "?",
                v.TryGetProperty("value", out var val) ? val.GetString() ?? "" : "",
                v.TryGetProperty("type", out var ty) ? ty.GetString() ?? "" : "",
                v.TryGetProperty("variablesReference", out var vr) ? vr.GetInt32() : 0));
        return list;
    }

    public async Task<EvaluateResult> EvaluateAsync(string expression, int? frameId, string? context, CancellationToken ct = default)
    {
        var args = new Dictionary<string, object> { ["expression"] = expression, ["context"] = context ?? "repl" };
        if (frameId is int fid) args["frameId"] = fid;
        JsonElement resp;
        try { resp = await _client.RequestAsync("evaluate", args, ct); }
        catch (DapException ex) { throw new InvalidOperationException(EvaluateErrors.Describe(ex.AdapterMessage), ex); }
        var body = resp.GetProperty("body");
        return new EvaluateResult(
            body.TryGetProperty("result", out var r) ? r.GetString() ?? "" : "",
            body.TryGetProperty("type", out var ty) ? ty.GetString() ?? "" : "",
            body.TryGetProperty("variablesReference", out var vr) ? vr.GetInt32() : 0);
    }

    public async Task<ExceptionInfo?> GetExceptionInfoAsync(int threadId, CancellationToken ct = default)
    {
        try
        {
            var resp = await _client.RequestAsync("exceptionInfo", new { threadId }, ct);
            var body = resp.GetProperty("body");
            string id = body.TryGetProperty("exceptionId", out var ei) ? ei.GetString() ?? "" : "";
            string desc = body.TryGetProperty("description", out var d) ? d.GetString() ?? "" : "";
            string? details = body.TryGetProperty("details", out var det) ? det.ToString() : null;
            return new ExceptionInfo(id, desc, details);
        }
        catch (DapException) { return null; }
    }

    public ValueTask DisposeAsync()
    {
        _ending = true;
        _watch.Cancel();
        _client.Dispose();
        EndLaunchedProgram();
        return ValueTask.CompletedTask;
    }

    // A process netcoredbg reported as the program it launched, if it is one: it exists, and it
    // started after netcoredbg did. Null for a client with no netcoredbg process of its own.
    LaunchedProgram? IdentifyLaunchedProgram(int pid)
    {
        if (_client.AdapterStartTime is not { } adapterStart) return null;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            var start = p.StartTime;
            return start >= adapterStart ? new LaunchedProgram(pid, start) : null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { return null; } // already gone
    }

    // A launched program never outlives its engine (#62). Disposing the client kills netcoredbg's
    // process tree, which ends the program only while netcoredbg is alive. When netcoredbg is already gone (it died, or exited on a disconnect that
    // did not end the program), nothing leads to the program any more: on Linux it is re-parented
    // and can keep netcoredbg's pipes open, so even the lost connection goes unseen (#60). End it by
    // the identity netcoredbg reported, unless the start time says the pid now belongs to another.
    void EndLaunchedProgram()
    {
        if (_program is not { } program) return;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(program.Pid);
            if (p.StartTime == program.StartTime && !p.HasExited) p.Kill(entireProcessTree: true);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { /* already gone */ }
    }
}

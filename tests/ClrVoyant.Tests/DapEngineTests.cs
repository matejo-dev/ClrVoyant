using System.Text.Json;
using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Tests.Fakes;

namespace ClrVoyant.Tests;

/// <summary>
/// DapEngine over a scripted in-memory adapter: only the translation between the
/// engine's contract and the DAP conversation that does not need a real netcoredbg.
/// </summary>
public class DapEngineTests : IDisposable
{
    static readonly TimeSpan Bound = FakeAdapter.Bound;

    readonly FakeAdapter _adapter = new();
    readonly DapEngine _engine;
    // The engine refuses a program that does not exist before it talks to the adapter, so the
    // program launched here is a real (empty) file; the scripted adapter never runs it.
    readonly string _program = Path.Combine(Path.GetTempPath(), $"clrvoyant-dapengine-{Guid.NewGuid():N}.dll");

    public DapEngineTests()
    {
        File.WriteAllBytes(_program, []);
        _engine = new DapEngine(_adapter.Client);
    }

    public void Dispose()
    {
        _engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _adapter.Dispose();
        File.Delete(_program);
    }

    // The standard launch/attach conversation: initialize -> launch -> 'initialized' ->
    // configurationDone -> (launch response + process event).
    void ScriptHandshake(int pid = 4321, string? configurationDoneRefusal = null)
    {
        JsonElement? startRequest = null;
        _adapter.Script((req, a) =>
        {
            switch (req.GetProperty("command").GetString())
            {
                case "initialize": a.Respond(req); break;
                case "launch":
                case "attach": startRequest = req; a.Event("initialized"); break;
                case "configurationDone" when configurationDoneRefusal is not null:
                    a.Reject(req, configurationDoneRefusal);
                    break;
                case "configurationDone":
                    a.Respond(req);
                    a.Respond(startRequest!.Value);
                    a.Event("process", new { systemProcessId = pid });
                    break;
                default: a.Respond(req); break;
            }
        });
    }

    async Task LaunchedAsync(LaunchRequest? request = null)
    {
        ScriptHandshake();
        await _engine.LaunchAsync(request ?? new LaunchRequest(_program)).WaitAsync(Bound);
    }

    // ---- launch / attach ----

    [Fact]
    public async Task Launch_sends_program_args_cwd_and_the_environment()
    {
        await LaunchedAsync(new LaunchRequest(_program, ["--flag"], Cwd: "work", StopAtEntry: true,
            Env: new Dictionary<string, string> { ["ASPNETCORE_ENVIRONMENT"] = "Staging", ["EMPTY"] = "" }));

        var args = _adapter.Find("launch")!.Value.GetProperty("arguments");
        Assert.Equal(_program, args.GetProperty("program").GetString());
        Assert.Equal("--flag", args.GetProperty("args")[0].GetString());
        Assert.Equal("work", args.GetProperty("cwd").GetString());
        Assert.True(args.GetProperty("stopAtEntry").GetBoolean());
        var env = args.GetProperty("env");
        Assert.Equal("Staging", env.GetProperty("ASPNETCORE_ENVIRONMENT").GetString());
        Assert.Equal("", env.GetProperty("EMPTY").GetString());
        Assert.Equal(4321, _engine.Pid);
        Assert.Equal(SessionState.Running, _engine.State);
    }

    [Fact]
    public async Task Launch_without_an_environment_sends_no_env_property()
    {
        await LaunchedAsync(new LaunchRequest(_program));

        Assert.False(_adapter.Find("launch")!.Value.GetProperty("arguments").TryGetProperty("env", out _));
    }

    [Fact]
    public async Task Launch_rejected_by_the_adapter_surfaces_its_message()
    {
        _adapter.Script((req, a) =>
        {
            switch (req.GetProperty("command").GetString())
            {
                case "initialize": a.Respond(req); break;
                case "launch": a.Reject(req, "cannot start 'app.dll'"); break;
            }
        });

        var ex = await Assert.ThrowsAsync<DapException>(() => _engine.LaunchAsync(new LaunchRequest(_program)).WaitAsync(Bound));
        Assert.Contains("cannot start 'app.dll'", ex.Message);
    }

    [Fact]
    public async Task Launch_fails_at_once_when_the_adapter_dies_mid_handshake()
    {
        _adapter.Script((req, a) =>
        {
            if (req.GetProperty("command").GetString() == "initialize") { a.Respond(req); return; }
            a.Eof(); // dies on the launch request
        });

        // Bounded by the harness well below the 15 s ready timeout: it must not wait that out.
        var ex = await Assert.ThrowsAsync<IOException>(() => _engine.LaunchAsync(new LaunchRequest(_program)).WaitAsync(Bound));
        Assert.Contains("closed", ex.Message);
        Assert.Equal(SessionState.Faulted, _engine.State);
    }

    [Fact]
    public async Task Launch_honours_a_cancelled_token_instead_of_reporting_a_timeout()
    {
        using var cts = new CancellationTokenSource();
        _adapter.Script((req, a) =>
        {
            if (req.GetProperty("command").GetString() == "initialize") a.Respond(req);
            // never answers launch, never sends 'initialized'
        });

        var launch = _engine.LaunchAsync(new LaunchRequest(_program), cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => launch.WaitAsync(Bound));
    }

    [Fact]
    public async Task Attach_sends_the_pid_and_reaches_running()
    {
        ScriptHandshake();
        await _engine.AttachAsync(777).WaitAsync(Bound);

        Assert.Equal(777, _adapter.Find("attach")!.Value.GetProperty("arguments").GetProperty("processId").GetInt32());
        Assert.Equal(SessionState.Running, _engine.State);
    }

    // ---- exit and output ----

    [Fact]
    public async Task Exited_event_reports_the_real_exit_code_once_even_though_terminated_follows()
    {
        await LaunchedAsync();
        var exits = new List<int?>();
        _engine.Exited += e => exits.Add(e.ExitCode);

        _adapter.Event("exited", new { exitCode = 3 });
        _adapter.Event("terminated");
        await SyncAsync();

        Assert.Equal([3], exits);
        Assert.Equal(SessionState.Exited, _engine.State);
    }

    [Fact]
    public async Task Terminated_without_exited_reports_the_end_once_with_no_exit_code()
    {
        await LaunchedAsync();
        var exits = new List<int?>();
        _engine.Exited += e => exits.Add(e.ExitCode);

        _adapter.Event("terminated");
        _adapter.Event("terminated");
        await SyncAsync();

        Assert.Equal([(int?)null], exits);
        Assert.Equal(SessionState.Exited, _engine.State);
    }

    [Fact]
    public async Task Exit_code_zero_is_reported_as_zero_not_as_unknown()
    {
        await LaunchedAsync();
        var exits = new List<int?>();
        _engine.Exited += e => exits.Add(e.ExitCode);

        _adapter.Event("exited", new { exitCode = 0 });
        await SyncAsync();

        Assert.Equal([0], exits);
    }

    [Fact]
    public async Task Debuggee_output_is_forwarded_with_its_category()
    {
        await LaunchedAsync();
        var got = new List<DebugOutput>();
        _engine.Output += o => got.Add(o);

        _adapter.Event("output", new { category = "stdout", output = "hello\n" });
        _adapter.Event("output", new { category = "stderr", output = "bad\n" });
        await SyncAsync();

        Assert.Equal([new DebugOutput("stdout", "hello\n"), new DebugOutput("stderr", "bad\n")], got);
    }

    // ---- terminate ----

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Terminate_passes_the_terminate_flag_to_disconnect(bool terminate)
    {
        await LaunchedAsync();

        await _engine.TerminateAsync(terminate).WaitAsync(Bound);

        var args = _adapter.Find("disconnect")!.Value.GetProperty("arguments");
        Assert.Equal(terminate, args.GetProperty("terminateDebuggee").GetBoolean());
        Assert.Equal(SessionState.Exited, _engine.State);
    }

    [Fact]
    public async Task Terminate_returns_promptly_when_the_adapter_is_already_dead()
    {
        await LaunchedAsync();
        _adapter.Eof();
        await ClosedAsync();

        await _engine.TerminateAsync(true).WaitAsync(Bound); // no 5 s disconnect wait on a closed client

        Assert.Equal(SessionState.Exited, _engine.State);
    }

    // ---- state ----

    [Fact]
    public async Task A_dead_adapter_makes_a_running_session_faulted()
    {
        await LaunchedAsync();
        Assert.Equal(SessionState.Running, _engine.State);

        _adapter.Eof();
        await ClosedAsync();

        Assert.Equal(SessionState.Faulted, _engine.State);
    }

    [Fact]
    public async Task A_dead_adapter_does_not_overwrite_a_normal_exit()
    {
        await LaunchedAsync();
        _adapter.Event("exited", new { exitCode = 0 });
        await SyncAsync();
        Assert.Equal(SessionState.Exited, _engine.State);

        _adapter.Eof();
        await ClosedAsync();

        Assert.Equal(SessionState.Exited, _engine.State);
    }

    // ---- end-of-session events ----

    [Fact]
    public async Task Terminate_alone_reports_the_end_once_though_the_adapter_says_nothing()
    {
        await LaunchedAsync();
        var exits = new List<int?>();
        _engine.Exited += e => exits.Add(e.ExitCode);

        await _engine.TerminateAsync(true).WaitAsync(Bound);

        Assert.Equal(new int?[] { null }, exits);
    }

    [Fact]
    public async Task Terminate_reports_the_end_exactly_once_even_if_the_adapter_reports_it_too()
    {
        await LaunchedAsync();
        var exits = new List<int?>();
        _engine.Exited += e => exits.Add(e.ExitCode);

        await _engine.TerminateAsync(true).WaitAsync(Bound);
        _adapter.Event("terminated"); // the adapter's own report of the same end
        await SyncAsync();

        Assert.Equal(new int?[] { null }, exits);
    }

    [Fact]
    public async Task A_dead_adapter_is_reported_once_as_a_lost_connection()
    {
        await LaunchedAsync();
        var faults = new List<string>();
        _engine.Faulted += faults.Add;
        var exits = new List<int?>();
        _engine.Exited += e => exits.Add(e.ExitCode);
        var closed = ClosedSignal();

        _adapter.Eof();
        await closed;

        Assert.Contains("closed", Assert.Single(faults));
        Assert.Empty(exits); // the debuggee's fate is unknown, not "exited"
    }

    [Fact]
    public async Task An_adapter_that_goes_away_after_a_normal_exit_is_not_a_fault()
    {
        await LaunchedAsync();
        var faults = new List<string>();
        _engine.Faulted += faults.Add;
        _adapter.Event("exited", new { exitCode = 0 });
        await SyncAsync();
        var closed = ClosedSignal();

        _adapter.Eof();
        await closed;

        Assert.Empty(faults);
    }

    [Fact]
    public async Task An_adapter_that_goes_away_after_terminate_is_not_a_fault()
    {
        await LaunchedAsync();
        var faults = new List<string>();
        _engine.Faulted += faults.Add;
        await _engine.TerminateAsync(true).WaitAsync(Bound);
        var closed = ClosedSignal();

        _adapter.Eof();
        await closed;

        Assert.Empty(faults);
    }

    [Fact]
    public async Task Disposing_the_engine_is_not_a_fault()
    {
        await LaunchedAsync();
        var faults = new List<string>();
        _engine.Faulted += faults.Add;

        await _engine.DisposeAsync();

        Assert.Empty(faults);
    }

    // ---- resume state ----

    [Fact]
    public async Task A_rejected_continue_leaves_the_state_as_it_was_and_an_accepted_one_runs()
    {
        await LaunchedAsync();
        _adapter.Event("stopped", new { reason = "breakpoint", threadId = 1 });
        await SyncAsync();
        Assert.Equal(SessionState.Stopped, _engine.State);
        _adapter.Script((req, a) =>
        {
            if (req.GetProperty("command").GetString() == "continue") a.Reject(req, "Thread is not stopped");
            else a.Respond(req);
        });

        await Assert.ThrowsAsync<DapException>(() => _engine.ContinueAsync(null).WaitAsync(Bound));
        Assert.Equal(SessionState.Stopped, _engine.State);

        _adapter.Script((req, a) => a.Respond(req));
        await _engine.ContinueAsync(null).WaitAsync(Bound);
        Assert.Equal(SessionState.Running, _engine.State);
    }

    [Fact]
    public async Task An_adapter_that_exits_instead_of_answering_disconnect_is_not_a_fault()
    {
        await LaunchedAsync();
        var faults = new List<string>();
        _engine.Faulted += faults.Add;
        var closed = ClosedSignal();
        _adapter.Script((req, a) =>
        {
            if (req.GetProperty("command").GetString() != "disconnect") a.Respond(req);
            else a.Eof(); // the adapter goes away mid-disconnect
        });

        await _engine.TerminateAsync(true).WaitAsync(Bound);
        await closed;

        Assert.Empty(faults);
    }

    // ---- variables are paged by the adapter ----

    [Fact]
    public async Task Variables_asks_the_adapter_for_the_window_and_reads_the_children()
    {
        await LaunchedAsync();
        _adapter.Script((req, a) =>
        {
            if (req.GetProperty("command").GetString() == "variables")
                a.Respond(req, new { variables = new object[]
                {
                    new { name = "a", value = "1", type = "int", variablesReference = 0 },
                    new { name = "list", value = "{List<int>}", type = "List<int>", variablesReference = 12 },
                    new { name = "bare" }, // value, type and reference are optional in DAP
                } });
            else a.Respond(req);
        });

        var vars = await _engine.GetVariablesAsync(5, start: 10, count: 3).WaitAsync(Bound);

        var sent = _adapter.Find("variables")!.Value.GetProperty("arguments");
        Assert.Equal(5, sent.GetProperty("variablesReference").GetInt32());
        Assert.Equal(10, sent.GetProperty("start").GetInt32());
        Assert.Equal(3, sent.GetProperty("count").GetInt32());
        Assert.Equal(["a", "list", "bare"], vars.Select(v => v.Name));
        Assert.Equal(12, vars[1].VariablesReference);
        Assert.Equal(("", "", 0), (vars[2].Value, vars[2].Type, vars[2].VariablesReference));
    }

    [Fact]
    public async Task Variables_without_a_window_sends_neither_start_nor_count()
    {
        await LaunchedAsync();
        _adapter.Script((req, a) => a.Respond(req, new { variables = Array.Empty<object>() }));

        await _engine.GetVariablesAsync(5, start: 0, count: 0).WaitAsync(Bound);

        var sent = _adapter.Find("variables")!.Value.GetProperty("arguments");
        Assert.False(sent.TryGetProperty("start", out _));
        Assert.False(sent.TryGetProperty("count", out _));
    }

    // ---- launch errors say what happened (debug_launch) ----

    [Fact]
    public async Task A_program_that_does_not_exist_is_refused_before_the_adapter_is_started()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"clrvoyant-missing-{Guid.NewGuid():N}", "app.dll");

        var ex = await Assert.ThrowsAsync<FileNotFoundException>(() => _engine.LaunchAsync(new LaunchRequest(missing)).WaitAsync(Bound));

        Assert.StartsWith($"The program '{missing}' does not exist; nothing was launched.", ex.Message);
        Assert.Empty(_adapter.Received);
    }

    [Fact]
    public async Task A_launch_netcoredbg_abandoned_after_its_startup_wait_is_typed_and_says_both_causes()
    {
        ScriptHandshake(configurationDoneRefusal: "Failed command 'configurationDone' : 0x80004005");

        // Typed, so the session manager can make the launch once more (#61).
        var ex = await Assert.ThrowsAsync<LaunchAbandonedException>(() => _engine.LaunchAsync(new LaunchRequest(_program)).WaitAsync(Bound));

        Assert.StartsWith(DapEngine.StartupTimeoutMessage, ex.Message);
        Assert.Contains($"Either '{_program}' is not a .NET program", ex.Message);
        Assert.Contains("started too slowly", ex.Message);
        Assert.DoesNotContain("debug_launch again", ex.Message); // the manager already did
        Assert.Equal("Failed command 'configurationDone' : 0x80004005", Assert.IsType<DapException>(ex.InnerException).AdapterMessage);
    }

    [Fact]
    public async Task Another_configurationDone_refusal_is_passed_on_as_the_adapter_said_it()
    {
        ScriptHandshake(configurationDoneRefusal: "Failed command 'configurationDone' : 0x80070057");

        var ex = await Assert.ThrowsAsync<DapException>(() => _engine.LaunchAsync(new LaunchRequest(_program)).WaitAsync(Bound));

        Assert.EndsWith("0x80070057", ex.Message);
    }

    // ---- an attach netcoredbg completes after its own 5 s limit (GitHub issue #81) ----

    const string AttachNotYet = "Failed command 'configurationDone' : 0x80004005";

    // configurationDone runs out of netcoredbg's limit; 'threads' is refused `refusals` times (the
    // attach is still going on) and answered from then on (it has completed).
    void ScriptLateAttach(int refusals, string refusal = AttachNotYet, Action? onRefused = null)
    {
        JsonElement? startRequest = null;
        _adapter.Script((req, a) =>
        {
            switch (req.GetProperty("command").GetString())
            {
                case "attach": startRequest = req; a.Event("initialized"); break;
                case "configurationDone": a.Respond(startRequest!.Value); a.Reject(req, refusal); break;
                case "threads" when refusals-- > 0: a.Reject(req, "Failed command 'threads' : 0x80004005"); onRefused?.Invoke(); break;
                case "threads": a.Respond(req, new { threads = new[] { new { id = 1, name = "t1" } } }); break;
                default: a.Respond(req); break;
            }
        });
    }

    string[] Commands() => [.. _adapter.Received.Select(r => r.GetProperty("command").GetString()!)];

    // The pid must be a live process: the engine stops waiting for one that has ended.
    [Fact]
    public async Task An_attach_that_completes_after_netcoredbgs_limit_is_an_attach()
    {
        ScriptLateAttach(refusals: 2);

        await _engine.AttachAsync(Environment.ProcessId).WaitAsync(Bound);

        Assert.Equal(SessionState.Running, _engine.State);
        Assert.Equal(["initialize", "attach", "configurationDone", "threads", "threads", "threads"], Commands());
    }

    [Fact]
    public async Task A_cancelled_attach_is_disconnected_only_once_it_has_completed()
    {
        using var cts = new CancellationTokenSource();
        ScriptLateAttach(refusals: 3, onRefused: cts.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _engine.AttachAsync(Environment.ProcessId, cts.Token).WaitAsync(Bound));

        await _engine.TerminateAsync(terminateDebuggee: false).WaitAsync(Bound);

        // A disconnect before the last 'threads' (the first one answered) would freeze the target.
        Assert.Equal(["threads", "threads", "threads", "threads", "disconnect"], Commands()[3..]);
    }

    [Fact]
    public async Task An_attach_that_never_completes_fails_saying_the_process_may_be_frozen()
    {
        using var adapter = new FakeAdapter();
        await using var engine = new DapEngine(adapter.Client) { LateAttachLimit = TimeSpan.FromMilliseconds(300) };
        adapter.Script((req, a) =>
        {
            switch (req.GetProperty("command").GetString())
            {
                case "attach": a.Respond(req); a.Event("initialized"); break;
                case "configurationDone": a.Reject(req, AttachNotYet); break;
                case "threads": a.Reject(req, "Failed command 'threads' : 0x80004005"); break;
                default: a.Respond(req); break;
            }
        });

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => engine.AttachAsync(Environment.ProcessId).WaitAsync(Bound));

        Assert.StartsWith($"netcoredbg did not finish attaching to process {Environment.ProcessId}", ex.Message);
        Assert.Contains("0x80004005", ex.Message);
        Assert.Contains("frozen", ex.Message);
    }

    [Fact]
    public async Task A_refused_attach_is_passed_on_at_once_and_ending_it_waits_for_nothing()
    {
        ScriptLateAttach(refusals: int.MaxValue, refusal: "Failed command 'configurationDone' : 0x80131c08");

        var ex = await Assert.ThrowsAsync<DapException>(() => _engine.AttachAsync(Environment.ProcessId).WaitAsync(Bound));
        await _engine.TerminateAsync(terminateDebuggee: false).WaitAsync(Bound);

        Assert.EndsWith("0x80131c08", ex.Message);
        Assert.Equal(["initialize", "attach", "configurationDone", "disconnect"], Commands());
    }

    // ---- an attach must not meet a runtime that is still starting (GitHub issue #86) ----

    [Fact]
    public async Task A_process_that_has_just_started_is_attached_only_once_it_is_old_enough()
    {
        using var adapter = new FakeAdapter();
        var margin = DebuggeeProcess.AgeOf(Environment.ProcessId)!.Value + TimeSpan.FromMilliseconds(700);
        await using var engine = new DapEngine(adapter.Client) { StartupAge = margin };
        TimeSpan? ageAtAttach = null;
        adapter.Script((req, a) =>
        {
            if (req.GetProperty("command").GetString() == "attach")
            {
                ageAtAttach = DebuggeeProcess.AgeOf(Environment.ProcessId);
                a.Event("initialized");
            }
            a.Respond(req);
        });

        await engine.AttachAsync(Environment.ProcessId).WaitAsync(Bound);

        // Timers and the process's start time are only accurate to some milliseconds.
        Assert.True(ageAtAttach > margin - TimeSpan.FromMilliseconds(100), $"attached at age {ageAtAttach}, margin {margin}");
    }

    [Fact]
    public async Task An_attach_cancelled_while_it_waits_for_the_startup_never_touches_the_target()
    {
        using var adapter = new FakeAdapter();
        await using var engine = new DapEngine(adapter.Client) { StartupAge = TimeSpan.FromDays(1) };
        adapter.Script((req, a) => a.Respond(req));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => engine.AttachAsync(Environment.ProcessId, cts.Token).WaitAsync(Bound));
        await engine.TerminateAsync(terminateDebuggee: false).WaitAsync(Bound);

        Assert.Equal(["initialize", "disconnect"], adapter.Received.Select(r => r.GetProperty("command").GetString()));
    }

    [Fact]
    public void The_age_of_a_process_that_does_not_exist_is_unknown() => Assert.Null(DebuggeeProcess.AgeOf(int.MaxValue));

    // ---- pause needs a live thread; the engine checks it against the debugger's list (GitHub issue #21) ----

    // The adapter lists these threads, refuses pause with `pauseRefusal` (null: accepts it), and
    // accepts everything else.
    void ScriptThreads(int[] live, string? pauseRefusal = null, bool threadsRefused = false)
    {
        _adapter.Script((req, a) =>
        {
            switch (req.GetProperty("command").GetString())
            {
                case "threads" when threadsRefused: a.Reject(req, "threads unavailable"); break;
                case "threads": a.Respond(req, new { threads = live.Select(id => new { id, name = $"t{id}" }).ToArray() }); break;
                case "pause" when pauseRefusal is not null: a.Reject(req, pauseRefusal); break;
                default: a.Respond(req); break;
            }
        });
    }

    int PausedThread() => _adapter.Find("pause")!.Value.GetProperty("arguments").GetProperty("threadId").GetInt32();

    async Task StoppedOnThreadAsync(int threadId)
    {
        _adapter.Event("stopped", new { reason = "breakpoint", threadId });
        await SyncAsync();
    }

    [Fact]
    public async Task Pause_of_a_named_live_thread_sends_that_thread()
    {
        await LaunchedAsync();
        ScriptThreads([4, 9]);

        await _engine.PauseAsync(9).WaitAsync(Bound);

        Assert.Equal(9, PausedThread());
    }

    [Fact]
    public async Task Pause_of_a_named_thread_that_is_gone_is_refused_before_anything_is_sent()
    {
        await LaunchedAsync();
        ScriptThreads([4, 5]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.PauseAsync(9).WaitAsync(Bound));

        Assert.Equal("Thread 9 is not a thread of the target now (it may have exited since it was seen); nothing was paused. " +
            "Omit threadId to pause on a live thread (the whole process stops either way), or pass one of: 4, 5.", ex.Message);
        Assert.Null(_adapter.Find("pause")); // netcoredbg would stop the process, resume it and answer a bare E_FAIL
    }

    [Fact]
    public async Task Pause_without_a_thread_uses_the_thread_of_the_last_stop_while_it_is_alive()
    {
        await LaunchedAsync();
        await StoppedOnThreadAsync(5);
        ScriptThreads([4, 5]);

        await _engine.PauseAsync(null).WaitAsync(Bound);

        Assert.Equal(5, PausedThread());
    }

    [Fact]
    public async Task Pause_without_a_thread_after_the_thread_of_the_last_stop_exited_uses_a_live_one()
    {
        await LaunchedAsync();
        await StoppedOnThreadAsync(3); // a thread-pool thread that has retired since
        ScriptThreads([4, 5]);

        await _engine.PauseAsync(null).WaitAsync(Bound);

        Assert.Equal(4, PausedThread());
    }

    [Fact]
    public async Task Pause_before_any_stop_uses_the_first_live_thread()
    {
        await LaunchedAsync();
        ScriptThreads([4, 5]);

        await _engine.PauseAsync(null).WaitAsync(Bound);

        Assert.Equal(4, PausedThread());
    }

    [Fact]
    public async Task Pause_of_a_target_with_no_thread_listed_says_so_and_sends_nothing()
    {
        await LaunchedAsync();
        ScriptThreads([]);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.PauseAsync(null).WaitAsync(Bound));
        Assert.Contains("lists no thread", ex.Message);
        Assert.Contains("debug_status", ex.Message);

        ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.PauseAsync(7).WaitAsync(Bound));
        Assert.Contains("Thread 7 is not a thread of the target now", ex.Message);
        Assert.Null(_adapter.Find("pause"));
    }

    [Fact]
    public async Task A_refused_pause_says_what_happened_and_what_to_try()
    {
        await LaunchedAsync();
        ScriptThreads([4], pauseRefusal: "Failed command 'pause' : 0x80004005");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.PauseAsync(null).WaitAsync(Bound));

        Assert.Equal("The debugger refused to pause on thread 4 (DAP 'pause' failed: Failed command 'pause' : 0x80004005); the target was not paused. " +
            "netcoredbg answers this way when that thread has just exited or when it cannot stop the process. " +
            "Call pause again without threadId; if it keeps failing, set a breakpoint in code the target runs and use wait_for_any_stop.", ex.Message);
        Assert.IsType<DapException>(ex.InnerException);
    }

    [Fact]
    public async Task Pause_when_threads_cannot_be_listed_falls_back_to_the_thread_seen_last()
    {
        await LaunchedAsync();
        await StoppedOnThreadAsync(3);
        ScriptThreads([], threadsRefused: true);

        await _engine.PauseAsync(null).WaitAsync(Bound);

        Assert.Equal(3, PausedThread());
    }

    // Completes after the engine's own subscriber has seen the connection close (it subscribed first).
    Task ClosedSignal()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _adapter.Client.ConnectionClosed += _ => tcs.TrySetResult();
        return tcs.Task.WaitAsync(Bound);
    }

    // ---- requests carry the caller's token ----

    [Fact]
    public async Task A_cancelled_evaluate_does_not_wait_for_the_adapter()
    {
        await LaunchedAsync();
        using var cts = new CancellationTokenSource();

        // The adapter never answers 'evaluate' (the scripted handshake would answer everything,
        // making this a race between that answer and the cancellation).
        _adapter.Script((req, a) => { if (req.GetProperty("command").GetString() != "evaluate") a.Respond(req); });
        var eval = _engine.EvaluateAsync("Slow()", null, null, cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => eval.WaitAsync(Bound));
    }

    [Fact]
    public async Task A_rejected_evaluate_says_why_in_a_sentence_and_keeps_the_adapters_answer()
    {
        await LaunchedAsync();
        _adapter.Script((req, a) =>
        {
            if (req.GetProperty("command").GetString() == "evaluate") a.Reject(req, "error: 0x80070057");
            else a.Respond(req);
        });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _engine.EvaluateAsync("n.Nope()", null, null).WaitAsync(Bound));

        Assert.Equal(EvaluateErrors.Describe("error: 0x80070057"), ex.Message);
        Assert.Equal("error: 0x80070057", Assert.IsType<DapException>(ex.InnerException).AdapterMessage);
    }

    // ---- breakpoint binding ----

    [Fact]
    public async Task Source_breakpoint_reported_unverified_becomes_verified_on_the_breakpoint_event()
    {
        await LaunchedAsync();
        ScriptBreakpointReply("setBreakpoints", id: 5, thenEvent: new { reason = "changed", breakpoint = new { id = 5, verified = true } });

        var result = await _engine.SetBreakpointsAsync("Program.cs", [new BreakpointRequest(10)]).WaitAsync(Bound);

        var bp = Assert.Single(result);
        Assert.Equal(5, bp.Id);
        Assert.True(bp.Verified);
    }

    [Fact]
    public async Task Function_breakpoint_reported_unverified_becomes_verified_on_the_breakpoint_event()
    {
        await LaunchedAsync();
        ScriptBreakpointReply("setFunctionBreakpoints", id: 8, thenEvent: new { reason = "changed", breakpoint = new { id = 8, verified = true } });

        var result = await _engine.SetFunctionBreakpointsAsync([new FunctionBreakpointRequest("Calc.Compute")]).WaitAsync(Bound);

        var bp = Assert.Single(result);
        Assert.Equal("Calc.Compute", bp.FunctionName);
        Assert.True(bp.Verified);
    }

    [Fact]
    public async Task A_verification_that_arrives_before_the_response_is_not_lost()
    {
        await LaunchedAsync();
        // Event first, then a response that still says unverified: the newer event must win.
        _adapter.Script((req, a) =>
        {
            if (req.GetProperty("command").GetString() != "setBreakpoints") { a.Respond(req); return; }
            a.Event("breakpoint", new { reason = "changed", breakpoint = new { id = 6, verified = true } });
            a.Respond(req, new { breakpoints = new[] { new { id = 6, verified = false, line = 10 } } });
        });

        var result = await _engine.SetBreakpointsAsync("Program.cs", [new BreakpointRequest(10)]).WaitAsync(Bound);

        Assert.True(Assert.Single(result).Verified);
    }

    [Fact]
    public async Task A_breakpoint_that_never_binds_is_reported_unverified_after_the_bounded_wait()
    {
        await LaunchedAsync();
        ScriptBreakpointReply("setBreakpoints", id: 5, thenEvent: null);

        var result = await _engine.SetBreakpointsAsync("Program.cs", [new BreakpointRequest(10)]).WaitAsync(Bound);

        Assert.False(Assert.Single(result).Verified);
    }

    // ---- helpers ----

    // Reply to a breakpoint request with one UNverified breakpoint, then optionally announce its binding.
    void ScriptBreakpointReply(string command, int id, object? thenEvent)
    {
        _adapter.Script((req, a) =>
        {
            if (req.GetProperty("command").GetString() != command) { a.Respond(req); return; }
            a.Respond(req, new { breakpoints = new[] { new { id, verified = false, line = 10 } } });
            if (thenEvent is not null) a.Event("breakpoint", thenEvent);
        });
    }

    // Flush the read loop: a request answered after earlier events (the handshake script
    // answers anything it does not know) means those events were dispatched.
    async Task SyncAsync() => await _adapter.Client.RequestAsync("sync").WaitAsync(Bound);

    // Returns once the client has noticed the adapter is gone: a request fails either at
    // once (closed) or when closing drains it.
    async Task ClosedAsync() => await Assert.ThrowsAsync<IOException>(() => _adapter.Client.RequestAsync("probe").WaitAsync(Bound));
}

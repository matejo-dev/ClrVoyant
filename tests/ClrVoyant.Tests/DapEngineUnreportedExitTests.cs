using System.Diagnostics;
using System.Text.Json;
using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Tests.Fakes;
using ClrVoyant.Tests.Integration;

namespace ClrVoyant.Tests;

/// <summary>
/// The engine reports a debuggee's end that netcoredbg never reports (#50): a scripted adapter that
/// stays silent, in front of a real process the test ends. netcoredbg's own report, when it comes,
/// still wins inside the grace, and keeps its exit code when it comes later.
/// </summary>
public class DapEngineUnreportedExitTests : IDisposable
{
    // The watcher's interval plus its grace, with room for a slow machine.
    static readonly TimeSpan GuardBound = TimeSpan.FromSeconds(15);

    readonly FakeAdapter _adapter = new();
    readonly DapEngine _engine;
    readonly string _program = Path.Combine(Path.GetTempPath(), $"clrvoyant-unreported-{Guid.NewGuid():N}.dll");
    readonly List<Process> _started = new();

    public DapEngineUnreportedExitTests()
    {
        File.WriteAllBytes(_program, []);
        _engine = new DapEngine(_adapter.Client);
    }

    public void Dispose()
    {
        _engine.DisposeAsync().AsTask().GetAwaiter().GetResult();
        _adapter.Dispose();
        File.Delete(_program);
        foreach (var p in _started)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { /* already gone */ }
            p.Dispose();
        }
    }

    // A real process for the adapter to name as the debuggee: the sample app, quiet.
    Process StartDebuggee()
    {
        var psi = new ProcessStartInfo("dotnet", $"\"{TestPaths.SampleAppDll}\"") { UseShellExecute = false };
        psi.Environment["SAMPLE_QUIET"] = "1";
        var p = Process.Start(psi)!;
        _started.Add(p);
        return p;
    }

    // initialize -> launch -> 'initialized' -> configurationDone -> launch response + process event,
    // then silence: the adapter reports nothing about the end unless the test says so.
    async Task LaunchedAsync(int pid)
    {
        JsonElement? launch = null;
        _adapter.Script((req, a) =>
        {
            switch (req.GetProperty("command").GetString())
            {
                case "launch": launch = req; a.Event("initialized"); break;
                case "configurationDone":
                    a.Respond(req);
                    a.Respond(launch!.Value);
                    a.Event("process", new { systemProcessId = pid });
                    break;
                default: a.Respond(req); break;
            }
        });
        await _engine.LaunchAsync(new LaunchRequest(_program)).WaitAsync(FakeAdapter.Bound);
    }

    [Fact]
    public async Task An_end_netcoredbg_never_reports_is_reported_once_without_an_exit_code()
    {
        var debuggee = StartDebuggee();
        await LaunchedAsync(debuggee.Id);
        var exits = new List<DebuggeeExit>();
        var first = new TaskCompletionSource();
        _engine.Exited += e => { lock (exits) exits.Add(e); first.TrySetResult(); };

        debuggee.Kill();
        await first.Task.WaitAsync(GuardBound);
        await Task.Delay(1500); // a second report would come from the next watcher tick

        var exit = Assert.Single(exits);
        Assert.Null(exit.ExitCode);
        Assert.Equal(ExitSource.ProcessWatch, exit.Source);
        Assert.Equal(SessionState.Exited, _engine.State);
    }

    // #50's debuggees die at startup: one can be gone before the watch begins, between netcoredbg
    // reporting the process and the launch returning. Its end must still be reported.
    [Fact]
    public async Task A_debuggee_already_dead_when_the_launch_returns_is_reported_ended()
    {
        var debuggee = StartDebuggee();
        debuggee.Kill();
        Assert.True(debuggee.WaitForExit(10_000)); // reaped: its pid is gone from the system
        var first = new TaskCompletionSource<DebuggeeExit>();
        _engine.Exited += e => first.TrySetResult(e);

        await LaunchedAsync(debuggee.Id);
        var exit = await first.Task.WaitAsync(GuardBound);

        Assert.Null(exit.ExitCode);
        Assert.Equal(ExitSource.ProcessWatch, exit.Source);
        Assert.Equal(SessionState.Exited, _engine.State);
    }

    [Fact]
    public async Task A_late_exited_keeps_its_exit_code_without_a_second_end()
    {
        var debuggee = StartDebuggee();
        await LaunchedAsync(debuggee.Id);
        var exits = new List<DebuggeeExit>();
        var late = new List<int>();
        var first = new TaskCompletionSource();
        var lateSeen = new TaskCompletionSource();
        _engine.Exited += e => { lock (exits) exits.Add(e); first.TrySetResult(); };
        _engine.LateExitCode += c => { lock (late) late.Add(c); lateSeen.TrySetResult(); };

        debuggee.Kill();
        await first.Task.WaitAsync(GuardBound);
        _adapter.Event("exited", new { exitCode = 3 });
        _adapter.Event("terminated");
        _adapter.Event("exited", new { exitCode = 4 }); // only the first late code counts
        await lateSeen.Task.WaitAsync(FakeAdapter.Bound);
        await Task.Delay(300);

        Assert.Equal(ExitSource.ProcessWatch, Assert.Single(exits).Source);
        Assert.Equal([3], late);
    }

    [Fact]
    public async Task An_end_netcoredbg_reports_within_the_grace_keeps_its_exit_code_and_nothing_else_follows()
    {
        var debuggee = StartDebuggee();
        await LaunchedAsync(debuggee.Id);
        var exits = new List<DebuggeeExit>();
        var late = new List<int>();
        _engine.Exited += e => { lock (exits) exits.Add(e); };
        _engine.LateExitCode += c => { lock (late) late.Add(c); };

        debuggee.Kill();
        Assert.True(debuggee.WaitForExit(10_000));
        _adapter.Event("exited", new { exitCode = 7 });
        await Task.Delay(3500); // past the watcher's interval and grace

        var exit = Assert.Single(exits);
        Assert.Equal(7, exit.ExitCode);
        Assert.Equal(ExitSource.Debugger, exit.Source);
        Assert.Empty(late);
    }

    [Fact]
    public async Task Ending_the_session_on_purpose_stops_the_watch()
    {
        var debuggee = StartDebuggee();
        await LaunchedAsync(debuggee.Id);
        var exits = new List<DebuggeeExit>();
        _engine.Exited += e => { lock (exits) exits.Add(e); };

        await _engine.TerminateAsync(terminateDebuggee: true).WaitAsync(FakeAdapter.Bound);
        debuggee.Kill();
        await Task.Delay(3500);

        // The end TerminateAsync reported (the adapter sent none), nothing after it; and it is not
        // labelled as one the debugger reported, nor as one it failed to report (#66).
        Assert.Equal(ExitSource.SessionEnd, Assert.Single(exits).Source);
    }

    // On Linux a process whose parent has not reaped it stays in /proc as a zombie, still "alive"
    // to kill(pid, 0): netcoredbg leaves its debuggee that way when it does not report the end.
    // Here the parent is a shell that stops itself, so it cannot reap its child.
    [UnixFact]
    public async Task A_zombie_debuggee_counts_as_ended()
    {
        if (!OperatingSystem.IsLinux()) return; // reads /proc
        var psi = new ProcessStartInfo("sh") { UseShellExecute = false, RedirectStandardOutput = true };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add("sleep 1 & echo $!; kill -STOP $$");
        var shell = Process.Start(psi)!;
        _started.Add(shell);
        int child = int.Parse(shell.StandardOutput.ReadLine()!, System.Globalization.CultureInfo.InvariantCulture);

        await LaunchedAsync(child);
        var first = new TaskCompletionSource<DebuggeeExit>();
        _engine.Exited += e => first.TrySetResult(e);

        var exit = await first.Task.WaitAsync(GuardBound);

        Assert.Equal(ExitSource.ProcessWatch, exit.Source);
        Assert.Contains(") Z ", File.ReadAllText($"/proc/{child}/stat")); // still there, as a zombie
    }
}

using System.Diagnostics;
using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// Real netcoredbg: the debuggee environment, its output and exit code, and the
/// kill-versus-detach policy when a session ends.
/// </summary>
[Trait("Category", "Integration")]
public class IntegrationLifecycleTests
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    static SessionManager NewManager() => new(() => new DapEngine(TestPaths.Netcoredbg));

    static async Task CleanupAsync(SessionManager mgr)
    {
        foreach (var s in mgr.List())
        {
            try { await mgr.StopAsync(s.SessionId); } catch { }
        }
        await mgr.DisposeAsync();
    }

    const string EnvName = "CLRVOYANT_TEST_VALUE";
    const string EvalEnv = "System.Environment.GetEnvironmentVariable(\"" + EnvName + "\")";

    static async Task<string> EvaluateAtTopFrameAsync(SessionManager mgr, string expression)
    {
        var stack = await InspectionTools.GetCallstack(mgr, null, 0, 1);
        var result = await InspectionTools.Evaluate(mgr, expression, stack[0].Id);
        return result.Result;
    }

    [Fact]
    public async Task Launch_environment_reaches_the_debuggee_and_survives_restart()
    {
        var mgr = NewManager();
        try
        {
            await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDll,
                env: new Dictionary<string, string> { [EnvName] = "hello-env" });
            await BreakpointTools.SetBreakpoint(mgr, TestPaths.SampleAppSrc, TestPaths.BreakpointLine);
            var stop = await ExecutionTools.Continue(mgr, null, 20000);
            StopAssert.Stopped(mgr, stop);
            Assert.Contains("hello-env", await EvaluateAtTopFrameAsync(mgr, EvalEnv));

            await LifecycleTools.RestartDebugging(mgr);
            stop = await ExecutionTools.Continue(mgr, null, 20000);
            StopAssert.Stopped(mgr, stop);
            Assert.Contains("hello-env", await EvaluateAtTopFrameAsync(mgr, EvalEnv));
        }
        finally { await CleanupAsync(mgr); }
    }

    [Fact]
    public async Task Exit_code_and_stdout_of_a_finished_debuggee_are_reported()
    {
        var mgr = NewManager();
        try
        {
            // SampleApp prints its PID line and then exits with SAMPLE_EXIT_CODE when set.
            await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDll, stopAtEntry: true,
                env: new Dictionary<string, string> { ["SAMPLE_EXIT_CODE"] = "7" });
            if (LifecycleTools.DebugStatus(mgr).State != SessionState.Stopped)
                await ExecutionTools.WaitForAnyStop(mgr, 10000);

            var outcome = await ExecutionTools.Continue(mgr, null, 20000);

            StopAssert.ExitedWith(7, mgr, outcome);
            Assert.Equal(7, LifecycleTools.DebugStatus(mgr).ExitCode);
            Assert.Contains("SampleApp PID=", LifecycleTools.GetOutput(mgr).Text);
        }
        finally { await CleanupAsync(mgr); }
    }

    [Fact]
    public async Task Status_reads_the_cpu_time_of_the_running_debuggee_and_output_its_last_line_time()
    {
        var mgr = NewManager();
        try
        {
            // SampleApp prints a tick line every 500 ms: wait for one through get_output.
            await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDll);
            var watch = Stopwatch.StartNew();
            SessionOutput output;
            while (!(output = LifecycleTools.GetOutput(mgr)).Text.Contains("tick", StringComparison.Ordinal))
            {
                Assert.True(watch.Elapsed < Bound, $"no tick line in {Bound}: '{output.Text}'");
                await Task.Delay(100);
            }
            Assert.NotNull(output.LastOutputAt);
            Assert.True(output.ReadAt >= output.LastOutputAt.Value);

            // The pid read is the debuggee's (started by netcoredbg), and it has run code.
            var first = LifecycleTools.DebugStatus(mgr);
            Assert.Equal(SessionState.Running, first.State);
            Assert.True(first.CpuTimeMs > 0, $"cpuTimeMs={first.CpuTimeMs} for pid {first.Pid}");
            var second = LifecycleTools.DebugStatus(mgr);
            Assert.True(second.CpuTimeMs >= first.CpuTimeMs);
            Assert.True(second.ReadAt >= first.ReadAt);
        }
        finally { await CleanupAsync(mgr); }
    }

    // ---- kill vs detach ----

    static Process StartExternalSample()
    {
        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true };
        psi.ArgumentList.Add(TestPaths.SampleAppDll);
        return Process.Start(psi)!;
    }

    // Reads the sample's stdout until a 'tick' line shows up (proof it is still running).
    static async Task<string> NextTickAsync(Process p)
    {
        using var cts = new CancellationTokenSource(Bound);
        while (await ChildPipes.StdoutLines(p).ReadLineAsync(cts.Token) is { } line)
            if (line.StartsWith("tick", StringComparison.Ordinal)) return line;
        throw new InvalidOperationException("the process closed its stdout");
    }

    [Fact]
    public async Task Stopping_an_attached_session_leaves_the_process_running()
    {
        var proc = StartExternalSample();
        var mgr = NewManager();
        try
        {
            var info = await LifecycleTools.DebugAttach(mgr, proc.Id);
            await LifecycleTools.DebugStop(mgr, info.SessionId);

            // Still alive, and still doing its work after the debugger is gone.
            Assert.False(proc.HasExited);
            await NextTickAsync(proc);
            await NextTickAsync(proc);
            Assert.False(proc.HasExited);
        }
        finally
        {
            await CleanupAsync(mgr);
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
            proc.Dispose();
        }
    }

    [Fact]
    public async Task Stopping_an_attached_session_with_terminate_true_kills_the_process()
    {
        var proc = StartExternalSample();
        var mgr = NewManager();
        try
        {
            var info = await LifecycleTools.DebugAttach(mgr, proc.Id);
            await LifecycleTools.DebugStop(mgr, info.SessionId, terminate: true);

            Assert.True(proc.WaitForExit((int)Bound.TotalMilliseconds));
        }
        finally
        {
            await CleanupAsync(mgr);
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
            proc.Dispose();
        }
    }

    [Fact]
    public async Task Stopping_a_launched_session_kills_the_debuggee()
    {
        var mgr = NewManager();
        try
        {
            var info = await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDll);
            using var debuggee = Process.GetProcessById(info.Pid);

            await LifecycleTools.DebugStop(mgr, info.SessionId);

            Assert.True(debuggee.WaitForExit((int)Bound.TotalMilliseconds));
        }
        finally { await CleanupAsync(mgr); }
    }
}

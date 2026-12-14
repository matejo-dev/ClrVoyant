using System.Diagnostics;
using System.Runtime.InteropServices;
using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Server;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// A program this server launched does not outlive its session, even when netcoredbg is no longer
/// there to end it (#60). Killing netcoredbg's process tree reaches the program only while netcoredbg
/// is alive; these are the two ways it can be gone first. A program the session was told to leave
/// running stays (on Linux; on Windows it does not, for a reason outside this server: #62).
/// </summary>
[Trait("Category", "Integration")]
public class LaunchedProgramEndsTests
{
    const int BoundMs = 30_000;

    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr process);
    [DllImport("ntdll.dll")] static extern int NtResumeProcess(IntPtr process);
    [DllImport("libc", SetLastError = true)] static extern int kill(int pid, int sig);
    const int SIGCONT = 18, SIGSTOP = 19; // Linux, x64 and arm64

    static void Suspend(Process p) =>
        Assert.True((OperatingSystem.IsWindows() ? NtSuspendProcess(p.Handle) : kill(p.Id, SIGSTOP)) == 0,
            $"could not suspend the launched program ({p.Id}) (errno {Marshal.GetLastPInvokeError()} on Linux)");
    // Best effort: the program may already have been ended, which is what the test hopes for.
    static void Resume(Process p) { if (OperatingSystem.IsWindows()) NtResumeProcess(p.Handle); else kill(p.Id, SIGCONT); }

    static SessionManager NewManager() => new(() => new DapEngine(TestPaths.Netcoredbg));

    static async Task CleanupAsync(SessionManager mgr, Process? program)
    {
        foreach (var s in mgr.List())
            try { await mgr.StopAsync(s.SessionId); } catch { /* best effort */ }
        await mgr.DisposeAsync();
        try { if (program is { HasExited: false }) program.Kill(entireProcessTree: true); } catch { /* already gone */ }
    }

    // netcoredbg gives a program's runtime a fixed 5 s to reach it, then abandons the launch without
    // ending the program, and waits for a disconnect (measured with 3.2.0 on Windows and Linux).
    // Hold the program suspended from its first milliseconds, so its runtime reaches the debugger too
    // late, as on a slow cold start. The program is found by polling, so now and then its runtime gets
    // there first and the launch succeeds: that attempt did not create the case, and is made again.
    [Fact]
    public async Task A_launch_netcoredbg_abandons_leaves_no_copy_of_the_program_running()
    {
        const int Attempts = 3;
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            var before = Process.GetProcessesByName("dotnet").Select(p => p.Id).ToHashSet();
            var mgr = NewManager();
            Process? program = null;
            try
            {
                // Quiet, so it does not end by itself writing to netcoredbg's pipe once netcoredbg is gone.
                var launch = LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDll,
                    env: new Dictionary<string, string> { ["SAMPLE_QUIET"] = "1" });
                var sw = Stopwatch.StartNew();
                while (program is null && !launch.IsCompleted && sw.ElapsedMilliseconds < 10_000)
                {
                    program = Process.GetProcessesByName("dotnet").FirstOrDefault(p => !before.Contains(p.Id));
                    if (program is null) await Task.Delay(1);
                }
                if (program is null) continue; // the launch ended before its program was seen
                Suspend(program);
                var parent = ProcessLister.Enumerate().FirstOrDefault(e => e.Pid == program.Id).ParentPid;
                Assert.True(ProcessLister.Enumerate().Any(e => e.Pid == parent && e.Name?.StartsWith("netcoredbg", StringComparison.OrdinalIgnoreCase) == true),
                    $"the process suspended ({program.Id}) is not the one netcoredbg launched");

                InvalidOperationException ex;
                try { await launch; continue; } // suspended too late: its runtime had reached the debugger
                catch (InvalidOperationException e) { ex = e; }
                Assert.StartsWith(DapEngine.StartupTimeoutMessage, ex.Message);
                Assert.Empty(mgr.List());
                Resume(program); // if it survived, let it run, as it would for a user

                Assert.True(ServerKilledTests.Ends(program, out string seen), $"the program of the abandoned launch is still running ({seen})");
                return;
            }
            finally { await CleanupAsync(mgr, program); }
        }
        Assert.Fail($"in {Attempts} attempts netcoredbg never abandoned the launch: the program was not suspended before its runtime reached the debugger, so the case this test checks was never created");
    }

    [Fact]
    public async Task A_launched_program_ends_with_its_session_when_netcoredbg_died_first()
    {
        var mgr = NewManager();
        Process? program = null;
        try
        {
            var info = await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDll);
            program = Process.GetProcessById(info.Pid);
            int enginePid = ProcessLister.Enumerate().Single(e => e.Pid == info.Pid).ParentPid;
            using (var engine = Process.GetProcessById(enginePid))
            {
                engine.Kill(); // netcoredbg alone: the program's tree is untouched
                Assert.True(engine.WaitForExit(BoundMs));
            }

            await LifecycleTools.DebugStop(mgr);

            Assert.True(ServerKilledTests.Ends(program, out string seen), $"the launched program outlived its session ({seen})");
        }
        finally { await CleanupAsync(mgr, program); }
    }

    [UnixFact("On Windows the program ends within a second of netcoredbg's detach, before this server ends anything: #62.")]
    public async Task A_launched_program_the_session_was_told_to_leave_running_stays_running()
    {
        var mgr = NewManager();
        Process? program = null;
        try
        {
            // Quiet: its output goes through netcoredbg, and writing after netcoredbg is gone would end it.
            var info = await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDll,
                env: new Dictionary<string, string> { ["SAMPLE_QUIET"] = "1" });
            program = Process.GetProcessById(info.Pid);

            await LifecycleTools.DebugStop(mgr, terminate: false);
            await mgr.DisposeAsync();
            await Task.Delay(2000);

            Assert.False(program.HasExited, "debug_stop with terminate=false ended the launched program");
        }
        finally { await CleanupAsync(mgr, program); }
    }
}

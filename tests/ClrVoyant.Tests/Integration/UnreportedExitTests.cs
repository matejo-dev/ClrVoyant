using System.Diagnostics;
using System.Runtime.InteropServices;
using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Server;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// A debuggee that ends while netcoredbg cannot report it still ends the session (#50). netcoredbg
/// is suspended, so it reports nothing, as when ICorDebug waits forever on a dead debuggee; then the
/// program is killed. On Linux the program stays a zombie, since its parent is netcoredbg.
/// </summary>
[Trait("Category", "Integration")]
public class UnreportedExitTests
{
    [DllImport("ntdll.dll")] static extern int NtSuspendProcess(IntPtr process);
    [DllImport("ntdll.dll")] static extern int NtResumeProcess(IntPtr process);
    [DllImport("libc", SetLastError = true)] static extern int kill(int pid, int sig);
    const int SIGCONT = 18, SIGSTOP = 19; // Linux, x64 and arm64

    static void Suspend(Process p) =>
        Assert.True((OperatingSystem.IsWindows() ? NtSuspendProcess(p.Handle) : kill(p.Id, SIGSTOP)) == 0, "could not suspend netcoredbg");
    static void Resume(Process p) { if (OperatingSystem.IsWindows()) NtResumeProcess(p.Handle); else kill(p.Id, SIGCONT); }

    [Fact]
    public async Task A_debuggee_that_ends_while_netcoredbg_cannot_report_it_ends_the_session()
    {
        var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));
        Process? engine = null;
        try
        {
            var info = await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDll,
                env: new Dictionary<string, string> { ["SAMPLE_QUIET"] = "1" });
            int enginePid = ProcessLister.Enumerate().Single(e => e.Pid == info.Pid).ParentPid;
            engine = Process.GetProcessById(enginePid);
            Assert.StartsWith("netcoredbg", engine.ProcessName, StringComparison.OrdinalIgnoreCase);

            Suspend(engine);
            using (var program = Process.GetProcessById(info.Pid)) program.Kill();

            var sw = Stopwatch.StartNew();
            SessionInfo status;
            while ((status = LifecycleTools.DebugStatus(mgr)).State != SessionState.Exited && sw.Elapsed < TimeSpan.FromSeconds(20))
                await Task.Delay(100);

            Assert.Equal(SessionState.Exited, status.State);
            Assert.Null(status.ExitCode);
            Assert.Contains("netcoredbg did not report the exit", status.Message);
            Assert.Contains(info.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture), status.Message);
        }
        finally
        {
            if (engine is not null) { Resume(engine); engine.Dispose(); }
            foreach (var s in mgr.List())
                try { await mgr.StopAsync(s.SessionId); } catch { /* best effort */ }
            await mgr.DisposeAsync();
        }
    }
}

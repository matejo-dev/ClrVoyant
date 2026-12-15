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
        // A timeline of what the debugger and the engine said about the end, so a failure says which
        // end was recorded and when (#66).
        var clock = Stopwatch.StartNew();
        var timeline = new System.Collections.Concurrent.ConcurrentQueue<string>();
        void Note(string what) => timeline.Enqueue($"{clock.ElapsedMilliseconds,6} ms {what}");
        var mgr = new SessionManager(() =>
        {
            var client = new DapClient(TestPaths.Netcoredbg);
            client.ExitedEvent += body => Note($"DAP exited {body}");
            client.TerminatedEvent += body => Note($"DAP terminated {body}");
            client.ConnectionClosed += cause => Note($"DAP connection closed: {cause.Message}");
            var engine = new DapEngine(client);
            engine.Exited += exit => Note($"engine Exited {exit}");
            engine.Faulted += reason => Note($"engine Faulted: {reason}");
            return engine;
        });
        Process? engine = null;
        try
        {
            var info = await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDll,
                env: new Dictionary<string, string> { ["SAMPLE_QUIET"] = "1" });
            Note($"launched pid {info.Pid}, state {LifecycleTools.DebugStatus(mgr).State}");
            int enginePid = ProcessLister.Enumerate().Single(e => e.Pid == info.Pid).ParentPid;
            engine = Process.GetProcessById(enginePid);
            Assert.StartsWith("netcoredbg", engine.ProcessName, StringComparison.OrdinalIgnoreCase);

            Suspend(engine);
            Note($"netcoredbg {enginePid} suspended");
            using (var program = Process.GetProcessById(info.Pid))
            {
                program.Kill();
                Note($"program killed, exited at once: {program.WaitForExit(0)}");
            }

            var sw = Stopwatch.StartNew();
            SessionInfo status;
            while ((status = LifecycleTools.DebugStatus(mgr)).State != SessionState.Exited && sw.Elapsed < TimeSpan.FromSeconds(20))
                await Task.Delay(100);
            Note($"status {status.State}");

            string seen = Describe(status, LifecycleTools.GetOutput(mgr, maxChars: 2000), timeline);
            Assert.True(status.State == SessionState.Exited, seen);
            Assert.True(status.ExitCode is null, seen);
            Assert.True(status.Message?.Contains("netcoredbg did not report the exit", StringComparison.Ordinal) == true, seen);
            Assert.True(status.Message.Contains(info.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal), seen);
        }
        finally
        {
            if (engine is not null) { Resume(engine); engine.Dispose(); }
            foreach (var s in mgr.List())
                try { await mgr.StopAsync(s.SessionId); } catch { /* best effort */ }
            await mgr.DisposeAsync();
        }
    }

    static string Describe(SessionInfo status, SessionOutput output, IEnumerable<string> timeline) =>
        $"state {status.State}, exit code {status.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"}, " +
        $"message {status.Message ?? "none"}\n" +
        $"timeline:\n  {string.Join("\n  ", timeline)}\n" +
        $"output tail ({output.Text.Length} chars):\n{output.Text}";
}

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
    [DllImport("libc", SetLastError = true)] static extern int mkfifo(string path, uint mode);

    static void Suspend(Process p) =>
        Assert.True(NtSuspendProcess(p.Handle) == 0, $"could not suspend the launched program ({p.Id})");

    [DllImport("ntdll.dll")]
    static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref ProcessBasicInformation info, int size, out int returned);

    [StructLayout(LayoutKind.Sequential)]
    struct ProcessBasicInformation
    {
        public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, InheritedFromUniqueProcessId;
    }

    // A process's parent, read for that process alone: enumerating every process (WMI on Windows)
    // takes too long to catch a program in its first milliseconds. 0 when it cannot be read.
    static int ParentOf(Process p)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var info = new ProcessBasicInformation();
                return NtQueryInformationProcess(p.Handle, 0, ref info, Marshal.SizeOf<ProcessBasicInformation>(), out _) == 0
                    ? (int)info.InheritedFromUniqueProcessId : 0;
            }
            return ProcessLister.TryParseStat(File.ReadAllText($"/proc/{p.Id}/stat"), out _, out int parent, out _) ? parent : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return 0; // gone, or not ours to open
        }
    }

    // The first process with this name whose parent is parentPid; the others are only looked at.
    internal static Process? ChildNamed(string name, int parentPid, IReadOnlySet<int>? except = null)
    {
        Process? found = null;
        foreach (var p in Process.GetProcessesByName(name))
        {
            if (found is null && except?.Contains(p.Id) != true && ParentOf(p) == parentPid) found = p;
            else p.Dispose();
        }
        return found;
    }

    static SessionManager NewManager() => new(() => new DapEngine(TestPaths.Netcoredbg));

    static async Task CleanupAsync(SessionManager mgr, Process? program)
    {
        foreach (var s in mgr.List())
            try { await mgr.StopAsync(s.SessionId); } catch { /* best effort */ }
        await mgr.DisposeAsync();
        try { if (program is { HasExited: false }) program.Kill(entireProcessTree: true); } catch { /* already gone */ }
    }

    // netcoredbg gives a program's runtime a fixed 5 s to reach it, then abandons the launch without
    // ending the program, and waits for a disconnect (measured with the pinned builds: 3.2.0-1092
    // on Windows, 3.1.3-1062 on Linux). The session's end then ends that program, and the launch is
    // made once more in a new netcoredbg (#61).
    // Only the first attempt's program is held before its runtime starts, as on a slow cold start:
    // - Linux: the dotnet host is told to write its trace to a FIFO nobody reads, and blocks opening
    //   it before it loads the runtime (measured: still blocked after 6 s, libcoreclr not loaded).
    //   The env is the same for both attempts, so once the first program has ended the FIFO is read,
    //   and the second program goes through.
    // - Windows: the first program is suspended as soon as it is seen. It is found by polling, so now
    //   and then its runtime gets there first and the first launch succeeds: that attempt did not
    //   create the case, and is made again.
    [Fact]
    public async Task A_launch_netcoredbg_abandons_ends_its_program_and_is_made_once_more_in_a_new_netcoredbg()
    {
        const int Attempts = 3;
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            var earlierEngines = Process.GetProcessesByName("netcoredbg").Select(p => p.Id).ToHashSet();
            // Quiet, so it does not end by itself writing to netcoredbg's pipe once netcoredbg is gone.
            var env = new Dictionary<string, string> { ["SAMPLE_QUIET"] = "1" };
            string? fifo = null;
            if (!OperatingSystem.IsWindows())
            {
                fifo = Path.Combine(Path.GetTempPath(), $"clrvoyant-hold-{Guid.NewGuid():N}");
                Assert.True(mkfifo(fifo, 0x180 /* 0600 */) == 0, $"mkfifo failed (errno {Marshal.GetLastPInvokeError()})");
                env["COREHOST_TRACE"] = "1";
                env["COREHOST_TRACEFILE"] = fifo;
            }
            var mgr = NewManager();
            Process? engine = null, program = null;
            FifoDrain? drain = null;
            try
            {
                var launch = LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDll, env: env);
                // Only this launch's processes are touched: the netcoredbg this test process started
                // first, then that netcoredbg's child. Any other dotnet on the machine is left alone,
                // and so is the relaunch, which runs in a new netcoredbg.
                var sw = Stopwatch.StartNew();
                while (program is null && !launch.IsCompleted && sw.ElapsedMilliseconds < 10_000)
                {
                    if (engine is null) engine = ChildNamed("netcoredbg", Environment.ProcessId, except: earlierEngines);
                    else program = ChildNamed("dotnet", engine.Id);
                    if (program is null) await Task.Delay(1);
                }
                if (program is null) continue; // the launch ended before its program was seen
                if (OperatingSystem.IsWindows()) Suspend(program);
                else drain = new FifoDrain(fifo!, after: program);

                var info = await launch;
                if (info.Message is null) continue; // held too late: its runtime had reached the debugger

                Assert.Equal(SessionManager.RelaunchedNote, info.Message);
                Assert.Equal(info.SessionId, Assert.Single(mgr.List()).SessionId);
                Assert.NotEqual(program.Id, info.Pid);
                Assert.Equal(SessionState.Running, info.State);
                // Still held (if it survived), it cannot end by itself: only the first session's end can end it.
                Assert.True(ServerKilledTests.Ends(program, out string seen), $"the program of the abandoned launch is still running ({seen})");
                return;
            }
            finally
            {
                await CleanupAsync(mgr, program);
                drain?.Dispose();
                engine?.Dispose();
                if (fifo is not null) File.Delete(fifo);
            }
        }
        Assert.Fail($"in {Attempts} attempts netcoredbg never abandoned the launch: the program was not held before its runtime reached the debugger, so the case this test checks was never created");
    }

    /// <summary>Reads a FIFO, once <c>after</c> has ended, until disposed: the program that comes next
    /// can then open it and write its trace without blocking. Opened read-write, which on Linux does
    /// not wait for a writer; disposing writes one byte to wake a read in progress.</summary>
    sealed class FifoDrain : IDisposable
    {
        readonly string _path;
        readonly Task _reading;
        volatile bool _stop, _opened;

        public FifoDrain(string path, Process after)
        {
            _path = path;
            _reading = Task.Factory.StartNew(() =>
            {
                while (!_stop && !ServerKilledTests.HasEnded(after, out _)) Thread.Sleep(10); // earlier would let `after` go on
                if (_stop) return;
                using var fifo = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, bufferSize: 0);
                _opened = true;
                var buffer = new byte[64 * 1024];
                while (!_stop) _ = fifo.Read(buffer); // what was read is dropped; never 0: this handle is a writer too
            }, TaskCreationOptions.LongRunning);
        }

        public void Dispose()
        {
            _stop = true;
            if (_opened && !_reading.IsCompleted)
                using (var wake = new FileStream(_path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, bufferSize: 0))
                    wake.WriteByte(0);
            _reading.Wait(TimeSpan.FromSeconds(10));
        }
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

    // Leaving a program running is offered only for one the session attached to (#62): a launched
    // one ends on every OS, and the answer says it was ended although it was asked not to be.
    [Fact]
    public async Task A_launched_program_the_session_was_told_to_leave_running_is_ended_and_the_answer_says_so()
    {
        var mgr = NewManager();
        Process? program = null;
        try
        {
            // Quiet: its output goes through netcoredbg, and writing after netcoredbg is gone would end it.
            var info = await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDll,
                env: new Dictionary<string, string> { ["SAMPLE_QUIET"] = "1" });
            program = Process.GetProcessById(info.Pid);

            string answer = await LifecycleTools.DebugStop(mgr, terminate: false);

            Assert.StartsWith("stopped. ", answer);
            Assert.Contains("ended although terminate was false", answer);
            Assert.True(ServerKilledTests.Ends(program, out string seen), $"the launched program outlived its session ({seen})");
        }
        finally { await CleanupAsync(mgr, program); }
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// An attach that runs out of netcoredbg's fixed 5 s must not freeze the target (#81). The case is
/// created by suspending netcoredbg while it starts its own runtime, which it does with the target
/// already held by the debugger: when it is resumed its 5 s are over, and it answers 0x80004005
/// although it completes the attach moments later. Disconnecting in between froze the target for good.
/// </summary>
[Trait("Category", "Integration")]
public class LateAttachTests
{
    [DllImport("libc", SetLastError = true)] static extern int kill(int pid, int sig);
    const int SIGCONT = 18, SIGSTOP = 19; // Linux, x64 and arm64
    const int Attempts = 3;
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    const string LinuxOnly = "Linux-only: the moment to suspend netcoredbg is read from /proc/<pid>/maps.";

    [UnixFact(LinuxOnly)]
    public Task An_attach_past_netcoredbgs_limit_gives_a_working_session() => WithLateAttachAsync(async (mgr, attach, app) =>
    {
        var info = await attach.WaitAsync(Bound);
        Assert.Equal(SessionState.Running, info.State);

        await BreakpointTools.SetFunctionBreakpoint(mgr, "Calc.Compute");
        var stop = await mgr.WaitForAnyStopAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(SessionState.Stopped, stop?.State);

        await mgr.StopAsync(info.SessionId);
        await app.AssertRunsAsync("after the detach");
    });

    [UnixFact(LinuxOnly)]
    public Task An_attach_cancelled_before_it_completes_leaves_the_target_running() => WithLateAttachAsync(async (mgr, attach, app) =>
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => attach.WaitAsync(Bound));
        await app.AssertRunsAsync("after the cancelled attach");

        var again = await mgr.AttachAsync(app.Pid).WaitAsync(Bound);
        Assert.Equal(SessionState.Running, again.State);
    }, cancelWhileHeld: true);

    static async Task WithLateAttachAsync(Func<SessionManager, Task<SessionInfo>, App, Task> check, bool cancelWhileHeld = false)
    {
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            using var app = new App();
            await app.AssertRunsAsync("before the attach");
            await using var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));
            using var cts = new CancellationTokenSource();
            var earlier = Process.GetProcessesByName("netcoredbg").Select(p => p.Id).ToHashSet();

            var attach = mgr.AttachAsync(app.Pid, cts.Token);
            using var engine = await SuspendWhileItStartsItsRuntimeAsync(attach, earlier);
            if (engine is null) continue; // the attach was over before it could be suspended
            int printed;
            try
            {
                await Task.Delay(500); // what the app printed before it was held
                printed = app.Lines;
                await Task.Delay(5_000);
                printed = app.Lines - printed;
                if (cancelWhileHeld) cts.Cancel();
            }
            finally { _ = kill(engine.Id, SIGCONT); }

            // An app that went on printing was not held: the attach had completed first.
            if (printed == 0) { await check(mgr, attach, app); return; }
            try { await attach.WaitAsync(Bound); } catch (OperationCanceledException) { /* asked for above */ }
        }
        Assert.Fail($"in {Attempts} attempts netcoredbg was never suspended before its attach completed, so the case this test checks was never created");
    }

    static async Task<Process?> SuspendWhileItStartsItsRuntimeAsync(Task attach, IReadOnlySet<int> earlier)
    {
        Process? engine = null;
        while (!attach.IsCompleted)
        {
            engine ??= LaunchedProgramEndsTests.ChildNamed("netcoredbg", Environment.ProcessId, except: earlier);
            if (engine is not null && File.ReadAllText($"/proc/{engine.Id}/maps").Contains("libcoreclr.so", StringComparison.Ordinal))
            {
                Assert.True(kill(engine.Id, SIGSTOP) == 0, $"could not suspend netcoredbg (errno {Marshal.GetLastPInvokeError()})");
                return engine;
            }
            await Task.Delay(1);
        }
        engine?.Dispose();
        return null;
    }

    /// <summary>SampleApp started outside the debugger; it prints a line every 500 ms while it runs.</summary>
    sealed class App : IDisposable
    {
        readonly Process _process;
        int _lines;

        public App()
        {
            var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true };
            psi.ArgumentList.Add(TestPaths.SampleAppDll);
            _process = Process.Start(psi)!;
            _process.OutputDataReceived += (_, e) => { if (e.Data is not null) Interlocked.Increment(ref _lines); };
            _process.BeginOutputReadLine();
        }

        public int Pid => _process.Id;
        public int Lines => Volatile.Read(ref _lines);

        public async Task AssertRunsAsync(string when)
        {
            int target = Lines + 3;
            var waited = Stopwatch.StartNew();
            while (Lines < target && waited.Elapsed < Bound) await Task.Delay(50);
            Assert.True(Lines >= target, $"{when} the app printed {Lines - target + 3} lines in {Bound.TotalSeconds:0}s: it is frozen");
        }

        public void Dispose()
        {
            try { _process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { /* already gone */ }
            _process.Dispose();
        }
    }
}

using System.Diagnostics;
using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Server;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

// DIAGNOSTIC ONLY (not for merge), issue #50: launch the sample many times on linux-arm64, where
// some debuggees die of the #44 crash, and catch a launch whose debuggee is dead while the session
// still does not say Exited. For that launch keep the DAP trace and netcoredbg's engine log (written
// by DiagTrace when CLRVOYANT_DIAG_TRACE_DIR is set), take netcoredbg's native stacks with gdb, and
// keep watching whether the exit arrives late. Traces of ordinary launches are deleted, except the
// first few deaths that were reported, kept for comparison. Linux only (reads /proc).
// Runs only when CLRVOYANT_DIAG_EXIT_LOOP names the file to write the results to.
public class ExitLoopDiagTests
{
    const int KeptReportedDeaths = 3;

    [Fact]
    public async Task Exit_loop()
    {
        var resultFile = Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_EXIT_LOOP");
        if (string.IsNullOrEmpty(resultFile) || !OperatingSystem.IsLinux()) return;
        string traceDir = Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_TRACE_DIR")!;
        int launches = int.Parse(Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_LAUNCHES") ?? "100");
        var sample = Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_SAMPLE") is { Length: > 0 } d ? d : TestPaths.SampleAppDll;
        var env = (Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_LAUNCH_ENV") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries).Select(kv => kv.Split('=', 2)).ToDictionary(kv => kv[0], kv => kv[1]);
        void Log(string s) => File.AppendAllText(resultFile, $"{DateTime.UtcNow:HH:mm:ss.fff} {s}\n");
        Log($"debuggee env: {string.Join(", ", env.Select(kv => $"{kv.Key}={kv.Value}"))}");

        int deaths = 0, reported = 0, stuck = 0;
        for (int i = 0; i < launches; i++)
        {
            var before = Directory.Exists(traceDir) ? Directory.GetFiles(traceDir).ToHashSet() : [];
            var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));
            bool keep = false;
            try
            {
                var info = await LifecycleTools.DebugLaunch(mgr, sample, env: env);
                var deadline = DateTime.UtcNow.AddSeconds(5);
                string text = "";
                SessionState state = SessionState.Running;
                while (DateTime.UtcNow < deadline)
                {
                    var output = LifecycleTools.GetOutput(mgr);
                    text = output.Text; state = output.State;
                    if (text.Contains("SampleApp PID=", StringComparison.Ordinal) || state == SessionState.Exited) break;
                    await Task.Delay(50);
                }
                string proc = ProcState(info.Pid);
                bool dead = proc is "gone" || proc.StartsWith('Z');
                bool printed = text.Contains("SampleApp PID=", StringComparison.Ordinal);
                if (state == SessionState.Exited && !printed) { deaths++; reported++; keep = reported <= KeptReportedDeaths; }
                Log($"launch {i} pid={info.Pid} state={state} exit={LifecycleTools.DebugStatus(mgr).ExitCode} printed={printed} proc={proc}");

                if (dead && state != SessionState.Exited)
                {
                    deaths++; stuck++; keep = true;
                    Log($"STUCK launch {i}: debuggee {info.Pid} is {proc}, session says {state}");
                    CaptureEngine(i, info.Pid, traceDir, Log);
                    // Late, or never? Keep watching for 20 s more.
                    var sw = Stopwatch.StartNew();
                    while (sw.Elapsed < TimeSpan.FromSeconds(20) && LifecycleTools.DebugStatus(mgr).State != SessionState.Exited)
                        await Task.Delay(100);
                    var after = LifecycleTools.DebugStatus(mgr);
                    Log($"STUCK launch {i}: after {sw.ElapsedMilliseconds} ms more the session says {after.State} exit={after.ExitCode}");
                    CaptureEngine(i, info.Pid, traceDir, Log, suffix: "after");
                }
            }
            catch (Exception e) { Log($"launch {i} error {e.GetType().Name}: {e.Message}"); keep = true; }
            finally
            {
                var sw = Stopwatch.StartNew();
                foreach (var s in mgr.List())
                    try { await LifecycleTools.DebugStop(mgr, s.SessionId); } catch { }
                if (sw.ElapsedMilliseconds > 1000) Log($"launch {i}: debug_stop took {sw.ElapsedMilliseconds} ms");
                if (!keep && Directory.Exists(traceDir))
                    foreach (var f in Directory.GetFiles(traceDir).Where(f => !before.Contains(f) && !f.EndsWith(".txt", StringComparison.Ordinal)))
                        try { File.Delete(f); } catch { }
            }
        }
        Log($"TOTAL launches={launches} deaths={deaths} reported={reported} stuck={stuck}");
    }

    // "gone", or the State line of /proc/<pid>/status ("Z (zombie)", "S (sleeping)", ...).
    static string ProcState(int pid)
    {
        try
        {
            var line = File.ReadLines($"/proc/{pid}/status").FirstOrDefault(l => l.StartsWith("State:", StringComparison.Ordinal));
            return line?["State:".Length..].Trim() ?? "?";
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or IOException) { return "gone"; }
    }

    // netcoredbg is this test process's only netcoredbg child (sessions run one at a time).
    static void CaptureEngine(int launch, int debuggee, string dir, Action<string> log, string suffix = "now")
    {
        var engines = ProcessLister.Enumerate().Where(p => p.ParentPid == Environment.ProcessId
            && p.Name?.StartsWith("netcoredbg", StringComparison.Ordinal) == true).ToList();
        if (engines.Count == 0) { log($"STUCK launch {launch}: no netcoredbg child found"); return; }
        var engine = engines[0];
        string file = Path.Combine(dir, $"stuck-{launch}-{suffix}-ncdbg{engine.Pid}.txt");
        var lines = new List<string> { $"debuggee {debuggee}: {ProcState(debuggee)}" };
        foreach (var task in Directory.GetDirectories($"/proc/{engine.Pid}/task"))
        {
            string Read(string n) { try { return File.ReadAllText(Path.Combine(task, n)).Trim(); } catch { return "?"; } }
            lines.Add($"tid {Path.GetFileName(task)} comm={Read("comm")} wchan={Read("wchan")} stat={Read("stat")}");
        }
        lines.Add("--- gdb");
        try
        {
            var psi = new ProcessStartInfo("sudo", $"-n gdb -q -batch -nx -p {engine.Pid} -ex \"set pagination off\" -ex \"info threads\" -ex \"thread apply all bt 40\"")
            { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            using var gdb = Process.Start(psi)!;
            var o = ChildPipes.ReadToEnd(gdb.StandardOutput, "gdb stdout");
            var e = ChildPipes.ReadToEnd(gdb.StandardError, "gdb stderr");
            if (!gdb.WaitForExit(60_000)) { try { gdb.Kill(true); } catch { } }
            lines.Add(o.Wait(5000) ? o.Result : "<no stdout>");
            lines.Add(e.Wait(5000) ? e.Result : "<no stderr>");
        }
        catch (Exception ex) { lines.Add($"gdb failed: {ex.Message}"); }
        File.WriteAllLines(file, lines);
        log($"STUCK launch {launch}: engine state written to {Path.GetFileName(file)}");
    }
}

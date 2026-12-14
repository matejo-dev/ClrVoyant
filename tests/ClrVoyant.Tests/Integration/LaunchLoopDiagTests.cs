using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

// DIAGNOSTIC ONLY (not for merge): launches the sample many times through debug_launch and
// records which launches die before the program prints its PID line. Runs only when
// CLRVOYANT_DIAG_LAUNCH_LOOP names the file to write the results to.
public class LaunchLoopDiagTests
{
    [Fact]
    public async Task Launch_loop()
    {
        var resultFile = Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_LAUNCH_LOOP");
        if (string.IsNullOrEmpty(resultFile)) return;
        var netcoredbg = Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_NETCOREDBG") is { Length: > 0 } n ? n : TestPaths.Netcoredbg;
        int launches = int.TryParse(Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_LAUNCHES"), out var l) ? l : 60;
        int maxDeaths = int.TryParse(Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_MAX_DEATHS"), out var m) ? m : int.MaxValue;
        // Variables for the debuggee only ("NAME=value;NAME=value"), so the test host and
        // netcoredbg's own hosted runtime keep their defaults.
        var env = (Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_LAUNCH_ENV") ?? "")
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(kv => kv.Split('=', 2))
            .ToDictionary(kv => kv[0], kv => kv[1]);
        File.AppendAllText(resultFile, $"debuggee env: {string.Join(", ", env.Select(kv => $"{kv.Key}={kv.Value}"))}\n");

        int early = 0;
        for (int i = 0; i < launches; i++)
        {
            var mgr = new SessionManager(() => new DapEngine(netcoredbg));
            try
            {
                var sample = Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_SAMPLE") is { Length: > 0 } d ? d : TestPaths.SampleAppDll;
                var info = await LifecycleTools.DebugLaunch(mgr, sample, env: env);
                var deadline = DateTime.UtcNow.AddSeconds(5);
                string text = "";
                while (DateTime.UtcNow < deadline)
                {
                    var output = LifecycleTools.GetOutput(mgr);
                    text = output.Text;
                    if (text.Contains("SampleApp PID=", StringComparison.Ordinal) || output.State == SessionState.Exited) break;
                    await Task.Delay(50);
                }
                var status = LifecycleTools.DebugStatus(mgr);
                bool died = status.State == SessionState.Exited && !text.Contains("SampleApp PID=", StringComparison.Ordinal);
                if (died) early++;
                File.AppendAllText(resultFile,
                    $"{DateTime.UtcNow:HH:mm:ss.fff} launch {i} pid={info.Pid} state={status.State} exit={status.ExitCode} died={died}\n");
                if (early >= maxDeaths) { launches = i + 1; break; }
            }
            catch (Exception e)
            {
                File.AppendAllText(resultFile, $"{DateTime.UtcNow:HH:mm:ss.fff} launch {i} error {e.GetType().Name}: {e.Message}\n");
            }
            finally
            {
                foreach (var s in mgr.List())
                    try { await LifecycleTools.DebugStop(mgr, s.SessionId); } catch { }
            }
        }
        File.AppendAllText(resultFile, $"TOTAL launches={launches} died_early={early}\n");
    }
}

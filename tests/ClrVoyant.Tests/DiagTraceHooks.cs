using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Server;
using Xunit.Sdk;

[assembly: ClrVoyant.Tests.DiagTestName]

namespace ClrVoyant.Tests;

// DIAGNOSTIC ONLY (not for merge): feeds the DAP trace (CLRVOYANT_DIAG_TRACE_DIR) with the name
// of the running test and with a description of the processes around a netcoredbg whose request
// has waited more than 2 s: its children (the debuggee), whether the runtime is loaded in them,
// their CPU time, and how many netcoredbg / .NET hosts run on the machine.
static class DiagTraceHooks
{
#pragma warning disable CA2255
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Install()
    {
        if (DiagTrace.Dir is null) return;
        // #61: no 1 s WMI probe (Describe) while a request waits: WMI costs CPU on the machine exactly
        // while a slow start is being measured. The launch monitor reads the same facts with Toolhelp.
        DiagLaunchMonitor.Install();
        SessionManager.DiagAfterFailedLaunch = RelaunchAfterTimeout;
        DiagTrace.Children = OperatingSystem.IsWindows() ? DiagLaunchMonitor.ChildrenOf
            : pid => ChildrenOf(ProcessLister.Enumerate().ToArray(), pid).Select(p => p.Pid).ToArray();
        Directory.CreateDirectory(DiagTrace.Dir);
        File.AppendAllText(Path.Combine(DiagTrace.Dir, "tests.log"),
            $"{DateTime.UtcNow:HH:mm:ss.fff} host pid={Environment.ProcessId}\n");
        new Thread(PoolMonitor) { IsBackground = true, Name = "diag-pool-monitor" }.Start();
    }

    // On a dedicated thread (not the pool): every 250 ms, queue a no-op to the thread pool and
    // measure how long it takes to start. A late start means every worker thread is busy (or
    // blocked). pool.log gets a line for each late start, and a baseline every 5 s. While the
    // pool stays stuck for 2 s, dotnet-stack (if installed) captures every managed stack of this
    // process, at most 15 times and 4 s apart, into stacks-<n>.txt.
    static void PoolMonitor()
    {
        string log = Path.Combine(DiagTrace.Dir!, "pool.log");
        var last = DateTime.MinValue; var lastStack = DateTime.MinValue; int stacks = 0;
        while (true)
        {
            var queued = Stopwatch.StartNew();
            using var ran = new ManualResetEventSlim();
            ThreadPool.UnsafeQueueUserWorkItem(static e => e.Set(), ran, preferLocal: false);
            bool late = !ran.Wait(500);
            if (late)
            {
                Write(log, $"LATE  >500ms {Counters()} test={DiagTrace.CurrentTest}");
                if (!ran.Wait(1500) && stacks < 15 && DateTime.UtcNow - lastStack > TimeSpan.FromSeconds(4))
                {
                    lastStack = DateTime.UtcNow; stacks++;
                    string file = Path.Combine(DiagTrace.Dir!, $"stacks-{Environment.ProcessId}-{stacks}.txt");
                    Write(log, $"STUCK >2s  {Counters()} capturing {Path.GetFileName(file)}");
                    CaptureStacks(file);
                }
                ran.Wait();
                Write(log, $"ran after {queued.ElapsedMilliseconds}ms {Counters()}");
            }
            else if (DateTime.UtcNow - last > TimeSpan.FromSeconds(5))
            {
                last = DateTime.UtcNow;
                Write(log, $"ok    {queued.ElapsedMilliseconds}ms {Counters()}");
            }
            Thread.Sleep(250);
        }
    }

    // #61: after a launch netcoredbg abandoned at its startup limit, launch the same program once more
    // in a new session, so the launch monitor records a relaunch made right after a timeout (its row
    // is marked in the test column), then end that session. The failing test still sees its own
    // failure. Not for the two tests that make the timeout on purpose: one holds the program it finds
    // under netcoredbg, and would hold the relaunch too.
    static async Task RelaunchAfterTimeout(SessionManager mgr, LaunchRequest req, Exception failure)
    {
        if (!failure.Message.StartsWith(DapEngine.StartupTimeoutMessage, StringComparison.Ordinal)) return;
        string test = DiagTrace.CurrentTest ?? "?";
        if (test.StartsWith("LaunchErrorTests.", StringComparison.Ordinal) || test.StartsWith("LaunchedProgramEndsTests.", StringComparison.Ordinal)) return;
        DiagTrace.CurrentTest = test + " [diag relaunch after timeout]";
        try
        {
            var s = await mgr.LaunchAsync(req);
            try { await mgr.StopAsync(s.SessionId); } catch { /* diagnostic */ }
        }
        finally { DiagTrace.CurrentTest = test; }
    }

    static string Counters()
    {
        ThreadPool.GetMinThreads(out int minW, out _);
        ThreadPool.GetAvailableThreads(out int availW, out int availIo);
        ThreadPool.GetMaxThreads(out int maxW, out int maxIo);
        return string.Create(CultureInfo.InvariantCulture,
            $"threads={ThreadPool.ThreadCount} busyWorkers={maxW - availW} busyIo={maxIo - availIo} minWorkers={minW} pending={ThreadPool.PendingWorkItemCount} completed={ThreadPool.CompletedWorkItemCount} gcPause={GC.GetTotalPauseDuration().TotalMilliseconds:0}ms");
    }

    static void Write(string file, string line)
    {
        try { File.AppendAllText(file, $"{DateTime.UtcNow:HH:mm:ss.fff} {line}\n"); } catch { }
    }

    static void CaptureStacks(string file)
    {
        try
        {
            var psi = new ProcessStartInfo("dotnet-stack", $"report -p {Environment.ProcessId}")
            { RedirectStandardOutput = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            // Read synchronously on this dedicated thread: async reads would need the pool, which is
            // the thing that is stuck.
            string text = p.StandardOutput.ReadToEnd();
            p.WaitForExit(30000);
            File.WriteAllText(file, text);
        }
        catch (Exception e) { Write(file, $"dotnet-stack failed: {e.Message}"); }
    }

    static string Describe(int netcoredbgPid)
    {
        var table = ProcessLister.Enumerate().ToArray();
        var sb = new StringBuilder();
        var children = ChildrenOf(table, netcoredbgPid);
        sb.Append(CultureInfo.InvariantCulture, $"children={children.Length}");
        foreach (var c in children)
        {
            sb.Append(CultureInfo.InvariantCulture, $" [{c.Pid} {c.Name}");
            try
            {
                using var p = Process.GetProcessById(c.Pid);
                sb.Append(CultureInfo.InvariantCulture,
                    $" age={(DateTime.Now - p.StartTime).TotalMilliseconds:0}ms cpu={p.TotalProcessorTime.TotalMilliseconds:0}ms threads={p.Threads.Count} runtime={RuntimeLoaded(p)}");
            }
            catch (Exception e) { sb.Append(" ?").Append(e.GetType().Name); }
            sb.Append(']');
        }
        int ncdbg = table.Count(p => string.Equals(p.Name, "netcoredbg", StringComparison.OrdinalIgnoreCase));
        int hosts = table.Count(p => p.Name is { } n && (n.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            || n.Contains("SampleApp", StringComparison.OrdinalIgnoreCase) || n.Contains("ParentApp", StringComparison.OrdinalIgnoreCase)
            || n.Contains("testhost", StringComparison.OrdinalIgnoreCase)));
        sb.Append(CultureInfo.InvariantCulture, $" machine: netcoredbg={ncdbg} dotnet-hosts={hosts}");
        return sb.ToString();
    }

    // Windows keeps a dead parent's pid as ParentPid, and recycles pids: a process is a child only
    // if it was created no earlier than the parent (as ChildProcessWatcher checks).
    static ProcessEntry[] ChildrenOf(ProcessEntry[] table, int pid)
    {
        long parentStart = table.FirstOrDefault(p => p.Pid == pid).StartStamp;
        return table.Where(p => p.ParentPid == pid && parentStart > 0 && p.StartStamp >= parentStart).ToArray();
    }

    static string RuntimeLoaded(Process p)
    {
        try
        {
            if (OperatingSystem.IsLinux())
                return File.ReadAllText($"/proc/{p.Id}/maps").Contains("libcoreclr.so", StringComparison.Ordinal) ? "yes" : "no";
            foreach (ProcessModule m in p.Modules)
                if (string.Equals(m.ModuleName, "coreclr.dll", StringComparison.OrdinalIgnoreCase)) return "yes";
            return "no";
        }
        catch (Exception e) { return "?" + e.GetType().Name; }
    }
}

[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Method)]
sealed class DiagTestNameAttribute : BeforeAfterTestAttribute
{
    public override void Before(MethodInfo methodUnderTest)
    {
        string name = $"{methodUnderTest.DeclaringType?.Name}.{methodUnderTest.Name}";
        DiagTrace.CurrentTest = name;
        if (DiagTrace.Dir is { } dir)
            File.AppendAllText(Path.Combine(dir, "tests.log"), $"{DateTime.UtcNow:HH:mm:ss.fff} begin {name}\n");
    }

    public override void After(MethodInfo methodUnderTest)
    {
        if (DiagTrace.Dir is { } dir)
            File.AppendAllText(Path.Combine(dir, "tests.log"),
                $"{DateTime.UtcNow:HH:mm:ss.fff} end {methodUnderTest.DeclaringType?.Name}.{methodUnderTest.Name}\n");
    }
}

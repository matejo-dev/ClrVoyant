using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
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
        DiagTrace.Probe = Describe;
        DiagTrace.Children = pid => ProcessLister.Enumerate().Where(p => p.ParentPid == pid).Select(p => p.Pid).ToArray();
        Directory.CreateDirectory(DiagTrace.Dir);
        File.AppendAllText(Path.Combine(DiagTrace.Dir, "tests.log"),
            $"{DateTime.UtcNow:HH:mm:ss.fff} host pid={Environment.ProcessId}\n");
    }

    static string Describe(int netcoredbgPid)
    {
        var table = ProcessLister.Enumerate().ToArray();
        var sb = new StringBuilder();
        var children = table.Where(p => p.ParentPid == netcoredbgPid).ToArray();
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

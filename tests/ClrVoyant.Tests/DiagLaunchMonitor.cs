using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using ClrVoyant.Dap;

namespace ClrVoyant.Tests;

// DIAGNOSTIC ONLY (not for merge, #61): a timeline of every launch on Windows, from configurationDone
// sent (netcoredbg starts the program there) to its answer. Polls every ~15 ms, on its own thread:
//   - the program netcoredbg started: when it was created, when it first used CPU (netcoredbg
//     creates it suspended and resumes it after registering for the runtime's startup), when each
//     module first appears in it (hostfxr, hostpolicy, coreclr, CoreLib, the app's .dll, ...), and
//     whether it exited;
//   - netcoredbg itself: when mscordbi.dll first appears in it. dbgshim loads mscordbi from the
//     program's runtime folder when the runtime's startup reaches it, so that is the moment the
//     runtime start reached netcoredbg, also on a launch that then fails;
//   - the machine: CPU busy over the window, the CPU Defender (MsMpEng) and the top consumers used
//     in it, and the sample programs running that are not this launch's (leftovers).
// Writes the module timeline into the launch's DAP trace and one row per launch to launches.tsv.
static class DiagLaunchMonitor
{
    internal static void Install()
    {
        if (!OperatingSystem.IsWindows() || DiagTrace.Dir is null) return;
        DiagTrace.LaunchMonitor = Run;
    }

    /// <summary>The processes netcoredbg (<paramref name="pid"/>) started that are still running.</summary>
    internal static int[] ChildrenOf(int pid)
    {
        long parentCreated = CreationTime(pid);
        return Processes().Where(p => p.ParentPid == pid && parentCreated != 0 && CreationTime(p.Pid) >= parentCreated)
                          .Select(p => p.Pid).ToArray();
    }

    static readonly string Iter = Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_ITER") ?? "?";
    static readonly object FileGate = new();

    static readonly string[] Columns =
    [
        "utc", "iter", "test", "trace", "outcome", "cfgDoneMs", "processEventMs", "childPid",
        "childCreated", "childFirstCpu", "hostfxr", "hostpolicy", "coreclr", "corelib", "clrjit", "appDll",
        "mscordbiInNetcoredbg", "childModulesAtEnd", "childCpuMsAtEnd", "childExited", "runtime",
        "sysBusyPct", "msMpEngCpuMs", "topCpu", "leftoversBefore", "leftoversAfter", "pollCount", "maxPollGapMs",
        "firstModuleSnapshot", "failedSnapshotsBefore",
    ];

    static void Run(LaunchWatch w)
    {
        var trace = w.Trace;
        long startFt = w.StartUtc.ToFileTimeUtc();
        long Now() => trace.ElapsedMs - w.StartMs;
        long Rel(long fileTime) => (fileTime - startFt) / 10_000;

        var cpuBefore = CpuTable();
        GetSystemTimes(out long idle0, out long kernel0, out long user0);
        long ncdbgCreated = CreationTime(w.NetcoredbgPid);
        string leftoversBefore = SamplePrograms(w.NetcoredbgPid, exceptPid: 0);
        var dbgBaseline = new HashSet<string>(ModuleNames(w.NetcoredbgPid).Select(m => m.Name), StringComparer.OrdinalIgnoreCase);

        int child = 0; long childCreated = long.MinValue, childFirstCpu = -1, childExited = -1, childCpuMs = -1;
        var childMods = new Dictionary<string, (long At, string Path)>(StringComparer.OrdinalIgnoreCase);
        var dbgMods = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        long stopAt = -1, lastPoll = -1, maxGap = 0, firstSnapshot = -1; int polls = 0, snapshotFails = 0;
        while (true)
        {
            long now = Now();
            if (lastPoll >= 0) maxGap = Math.Max(maxGap, now - lastPoll);
            lastPoll = now; polls++;
            if (child == 0)
            {
                foreach (var p in Processes())
                {
                    if (p.ParentPid != w.NetcoredbgPid) continue;
                    long created = CreationTime(p.Pid);
                    if (created == 0 || created < ncdbgCreated) continue;
                    child = p.Pid; childCreated = Rel(created);
                    break;
                }
            }
            if (child != 0)
            {
                var mods = ModuleNames(child);
                if (mods.Count == 0) { if (firstSnapshot < 0) snapshotFails++; }
                else if (firstSnapshot < 0) firstSnapshot = now;
                foreach (var m in mods)
                    if (!childMods.ContainsKey(m.Name)) childMods[m.Name] = (now, m.Path);
                if (Times(child) is { } t)
                {
                    childCpuMs = (t.Kernel + t.User) / 10_000;
                    if (childFirstCpu < 0 && t.Kernel + t.User > 0) childFirstCpu = now;
                    if (childExited < 0 && t.Exit != 0) childExited = Rel(t.Exit);
                }
            }
            foreach (var m in ModuleNames(w.NetcoredbgPid))
                if (!dbgBaseline.Contains(m.Name) && !dbgMods.ContainsKey(m.Name)) dbgMods[m.Name] = now;

            if (stopAt < 0 && w.Ended.IsSet) stopAt = now + 300;
            if ((stopAt >= 0 && now >= stopAt) || now > 12_000) break;
            Thread.Sleep(10);
        }

        GetSystemTimes(out long idle1, out long kernel1, out long user1);
        long total = (kernel1 - kernel0) + (user1 - user0); // kernel time includes idle time
        double busy = total > 0 ? 100.0 * (total - (idle1 - idle0)) / total : -1;
        var cpuAfter = CpuTable();
        var deltas = cpuAfter
            .Where(kv => cpuBefore.ContainsKey(kv.Key))
            .Select(kv => (kv.Value.Name, Pid: kv.Key, Ms: (kv.Value.Cpu - cpuBefore[kv.Key].Cpu) / 10_000))
            .Where(d => d.Ms > 0).OrderByDescending(d => d.Ms).ToList();
        long msMpEng = deltas.Where(d => d.Name.Equals("MsMpEng.exe", StringComparison.OrdinalIgnoreCase)).Sum(d => d.Ms);
        bool msMpEngReadable = cpuAfter.Values.Any(v => v.Name.Equals("MsMpEng.exe", StringComparison.OrdinalIgnoreCase));
        string top = string.Join(' ', deltas.Take(5).Select(d => $"{d.Name}:{d.Pid}={d.Ms}"));
        string leftoversAfter = w.Outcome == "ok" ? "" : SamplePrograms(w.NetcoredbgPid, exceptPid: 0);

        string At(string name) => childMods.TryGetValue(name, out var v) ? v.At.ToString(CultureInfo.InvariantCulture) : "";
        string app = childMods.Where(kv => kv.Value.Path.Contains($"{Path.DirectorySeparatorChar}samples{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                                           && kv.Key.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                              .Select(kv => kv.Value.At).DefaultIfEmpty(-1).Min() is var a && a >= 0 ? a.ToString(CultureInfo.InvariantCulture) : "";
        string runtime = childMods.TryGetValue("coreclr.dll", out var cc) ? Path.GetFileName(Path.GetDirectoryName(cc.Path)) ?? "" : "";

        // The module timeline, in the DAP trace of this launch, ordered by first appearance.
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"child={child} created=+{(childCreated == long.MinValue ? "?" : childCreated)} firstCpu=+{childFirstCpu} exited={childExited} polls={polls} maxGap={maxGap}ms firstModuleSnapshot=+{firstSnapshot} failedSnapshotsBefore={snapshotFails}");
        trace.Line("tl", sb.ToString());
        foreach (var kv in childMods.OrderBy(kv => kv.Value.At))
            trace.Line("tl", $"+{kv.Value.At,6} child  {kv.Key}  {kv.Value.Path}");
        foreach (var kv in dbgMods.OrderBy(kv => kv.Value))
            trace.Line("tl", $"+{kv.Value,6} ncdbg  {kv.Key}");
        trace.Line("tl", $"machine busy={busy:0}% msmpeng={(msMpEngReadable ? msMpEng.ToString(CultureInfo.InvariantCulture) : "unreadable")}ms top: {top}");
        trace.Line("tl", $"leftovers before: {leftoversBefore}");
        if (leftoversAfter.Length > 0) trace.Line("tl", $"leftovers after: {leftoversAfter}");

        string[] row =
        [
            w.StartUtc.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture), Iter, w.Test, trace.Name, w.Outcome ?? "none",
            w.OutcomeMs.ToString(CultureInfo.InvariantCulture), w.ProcessEventMs.ToString(CultureInfo.InvariantCulture),
            child.ToString(CultureInfo.InvariantCulture),
            childCreated == long.MinValue ? "" : childCreated.ToString(CultureInfo.InvariantCulture),
            childFirstCpu.ToString(CultureInfo.InvariantCulture),
            At("hostfxr.dll"), At("hostpolicy.dll"), At("coreclr.dll"), At("System.Private.CoreLib.dll"), At("clrjit.dll"), app,
            dbgMods.TryGetValue("mscordbi.dll", out long dbi) ? dbi.ToString(CultureInfo.InvariantCulture) : "",
            childMods.Count.ToString(CultureInfo.InvariantCulture), childCpuMs.ToString(CultureInfo.InvariantCulture),
            childExited.ToString(CultureInfo.InvariantCulture), runtime,
            busy.ToString("0", CultureInfo.InvariantCulture), msMpEngReadable ? msMpEng.ToString(CultureInfo.InvariantCulture) : "unreadable",
            top, leftoversBefore, leftoversAfter, polls.ToString(CultureInfo.InvariantCulture), maxGap.ToString(CultureInfo.InvariantCulture),
            firstSnapshot.ToString(CultureInfo.InvariantCulture), snapshotFails.ToString(CultureInfo.InvariantCulture),
        ];
        string file = Path.Combine(DiagTrace.Dir!, "launches.tsv");
        lock (FileGate)
        {
            if (!File.Exists(file)) File.AppendAllText(file, string.Join('\t', Columns) + "\n");
            File.AppendAllText(file, string.Join('\t', row.Select(c => c.Replace('\t', ' ').Replace('\n', ' '))) + "\n");
        }
    }

    // The sample programs (any process with a module under a 'samples' folder) running on the machine,
    // with their parent, age and whether their runtime is loaded: a copy left by an earlier launch
    // shows here. The current launch's own program (netcoredbg's child) is marked.
    static string SamplePrograms(int netcoredbgPid, int exceptPid)
    {
        var sb = new StringBuilder();
        long now = DateTime.UtcNow.ToFileTimeUtc();
        string marker = $"{Path.DirectorySeparatorChar}samples{Path.DirectorySeparatorChar}";
        foreach (var p in Processes())
        {
            if (p.Pid == exceptPid) continue;
            if (!(p.Name.Equals("dotnet.exe", StringComparison.OrdinalIgnoreCase) || p.Name.EndsWith("App.exe", StringComparison.OrdinalIgnoreCase))) continue;
            var mods = ModuleNames(p.Pid);
            var sample = mods.FirstOrDefault(m => m.Path.Contains(marker, StringComparison.OrdinalIgnoreCase) && m.Name.EndsWith(".dll", StringComparison.OrdinalIgnoreCase));
            if (sample.Name is null) continue;
            long created = CreationTime(p.Pid);
            bool coreclr = mods.Any(m => m.Name.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase));
            string mine = p.ParentPid == netcoredbgPid ? " this-launch" : "";
            sb.Append(CultureInfo.InvariantCulture,
                $"[{p.Pid} {sample.Name} parent={p.ParentPid}{(ProcessAlive(p.ParentPid) ? "" : "(gone)")} age={(created == 0 ? -1 : (now - created) / 10_000)}ms coreclr={(coreclr ? "y" : "n")}{mine}] ");
        }
        return sb.Length == 0 ? "none" : sb.ToString().TrimEnd();
    }

    static bool ProcessAlive(int pid) => Times(pid) is { Exit: 0 };

    static Dictionary<int, (string Name, long Cpu)> CpuTable()
    {
        var table = new Dictionary<int, (string, long)>();
        foreach (var p in Processes())
            if (Times(p.Pid) is { } t) table[p.Pid] = (p.Name, t.Kernel + t.User);
        return table;
    }

    // ---- Win32 -------------------------------------------------------------------------------------

    readonly record struct ProcInfo(int Pid, int ParentPid, string Name);
    readonly record struct ModInfo(string Name, string Path);
    readonly record struct ProcTimes(long Created, long Exit, long Kernel, long User);

    static List<ProcInfo> Processes()
    {
        var list = new List<ProcInfo>();
        IntPtr snap = CreateToolhelp32Snapshot(0x2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == new IntPtr(-1)) return list;
        try
        {
            var e = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            for (bool ok = Process32FirstW(snap, ref e); ok; ok = Process32NextW(snap, ref e))
                list.Add(new ProcInfo((int)e.th32ProcessID, (int)e.th32ParentProcessID, e.szExeFile));
        }
        finally { CloseHandle(snap); }
        return list;
    }

    static List<ModInfo> ModuleNames(int pid)
    {
        var list = new List<ModInfo>();
        // A process that is being created (or is suspended before its loader ran) refuses the snapshot
        // (ERROR_PARTIAL_COPY, ERROR_BAD_LENGTH): it is simply read again at the next poll.
        IntPtr snap = CreateToolhelp32Snapshot(0x8 | 0x10 /* TH32CS_SNAPMODULE | TH32CS_SNAPMODULE32 */, (uint)pid);
        if (snap == new IntPtr(-1)) return list;
        try
        {
            var e = new MODULEENTRY32W { dwSize = (uint)Marshal.SizeOf<MODULEENTRY32W>() };
            for (bool ok = Module32FirstW(snap, ref e); ok; ok = Module32NextW(snap, ref e))
                list.Add(new ModInfo(e.szModule, e.szExePath));
        }
        finally { CloseHandle(snap); }
        return list;
    }

    static long CreationTime(int pid) => Times(pid)?.Created ?? 0;

    static ProcTimes? Times(int pid)
    {
        IntPtr h = OpenProcess(0x1000 /* PROCESS_QUERY_LIMITED_INFORMATION */, false, (uint)pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            return GetProcessTimes(h, out long c, out long x, out long k, out long u) ? new ProcTimes(c, x, k, u) : null;
        }
        finally { CloseHandle(h); }
    }

#pragma warning disable CA1838, SYSLIB1054, CA1401, CA2101 // diagnostic code: plain DllImport is enough
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PROCESSENTRY32W
    {
        public uint dwSize, cntUsage, th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID, cntThreads, th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MODULEENTRY32W
    {
        public uint dwSize, th32ModuleID, th32ProcessID, GlblcntUsage, ProccntUsage;
        public IntPtr modBaseAddr;
        public uint modBaseSize;
        public IntPtr hModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szExePath;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32FirstW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Process32NextW(IntPtr snap, ref PROCESSENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Module32FirstW(IntPtr snap, ref MODULEENTRY32W e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern bool Module32NextW(IntPtr snap, ref MODULEENTRY32W e);
    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
    [DllImport("kernel32.dll")] static extern bool GetProcessTimes(IntPtr h, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
#pragma warning restore CA1838, SYSLIB1054, CA1401, CA2101
}

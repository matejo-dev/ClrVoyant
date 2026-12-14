using System.ComponentModel;
using System.Diagnostics;

namespace ClrVoyant.Dap;

/// <summary>
/// The debuggee's process as the operating system sees it, so the engine can tell it has ended
/// even when the debugger never says so (#50). Identity is fixed when it is opened, so a pid the
/// system later gives to another process reads as ended, never as the debuggee still running:
/// on Windows by holding a handle to the process; on Linux by its start time in /proc.
/// </summary>
sealed class DebuggeeProcess : IDisposable
{
    readonly Process? _handle;
    readonly int _pid;
    readonly string? _startTicks;

    DebuggeeProcess(Process handle) => _handle = handle;
    DebuggeeProcess(int pid, string startTicks) { _pid = pid; _startTicks = startTicks; }

    /// <summary>The live process with this pid, or null when there is none or it cannot be
    /// watched (then the engine relies on the debugger alone).</summary>
    public static DebuggeeProcess? Open(int pid)
    {
        if (pid <= 0) return null;
        if (OperatingSystem.IsLinux())
            return ReadStat(pid) is { } stat && !Ended(stat.State) ? new DebuggeeProcess(pid, stat.StartTicks) : null;
        Process? p = null;
        try
        {
            p = Process.GetProcessById(pid);
            if (p.HasExited) { p.Dispose(); return null; } // also opens the handle now, while the pid is still its own
            return new DebuggeeProcess(p);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            p?.Dispose();
            return null; // gone already, or not ours to open
        }
    }

    /// <summary>Whether the process has ended. On Linux a process that has exited but that its
    /// parent (netcoredbg) has not reaped stays in /proc as a zombie: that counts as ended.</summary>
    public bool HasEnded()
    {
        if (_handle is not null)
        {
            try { return _handle.HasExited; }
            catch (InvalidOperationException) { return true; }
            catch (Win32Exception) { return false; } // cannot tell: never claim an end
        }
        return ReadStat(_pid) is not { } stat || Ended(stat.State) || stat.StartTicks != _startTicks;
    }

    // Z: zombie (exited, not reaped); X: dead.
    static bool Ended(char state) => state is 'Z' or 'X';

    // Fields of /proc/<pid>/stat after the command name, which is in parentheses and may contain
    // spaces: the state is field 3 and the start time field 22 (proc(5)).
    static (char State, string StartTicks)? ReadStat(int pid)
    {
        string stat;
        try { stat = File.ReadAllText($"/proc/{pid}/stat"); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        int close = stat.LastIndexOf(')');
        if (close < 0) return null;
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 19 && fields[0].Length > 0 ? (fields[0][0], fields[19]) : null;
    }

    public void Dispose() => _handle?.Dispose();
}

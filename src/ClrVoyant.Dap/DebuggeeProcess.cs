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
    readonly bool _endedAtOpen;

    DebuggeeProcess(Process handle) => _handle = handle;
    DebuggeeProcess(int pid, string startTicks) { _pid = pid; _startTicks = startTicks; }
    DebuggeeProcess() => _endedAtOpen = true;

    /// <summary>The process with this pid as the debugger just reported it, or null only when it
    /// cannot be watched (no access to it): then the engine relies on the debugger alone. A process
    /// that has already ended is returned, ended: the debugger reported this pid moments ago, so it
    /// can have died before the watch began (#50's debuggees die at startup), and its end must still
    /// be reported. On Linux a pid gone from /proc was reaped already; that it was reused by another
    /// process in the moments since the debugger reported it is not ruled out, and is negligible.</summary>
    public static DebuggeeProcess? Open(int pid)
    {
        if (pid <= 0) return null;
        if (OperatingSystem.IsLinux())
        {
            return ReadStat(pid) switch
            {
                { Gone: true } => new DebuggeeProcess(),
                { Stat: { } stat } when Ended(stat.State) => new DebuggeeProcess(),
                { Stat: { } stat } => new DebuggeeProcess(pid, stat.StartTicks),
                _ => null, // unreadable or unparsable: cannot tell
            };
        }
        Process? p = null;
        try
        {
            p = Process.GetProcessById(pid); // opens the handle now, while the pid is still its own
            if (!p.HasExited) return new DebuggeeProcess(p);
            p.Dispose();
            return new DebuggeeProcess();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            p?.Dispose();
            return new DebuggeeProcess(); // no such process any more, or it exited while being opened
        }
        catch (Win32Exception)
        {
            p?.Dispose();
            return null; // not ours to open
        }
    }

    /// <summary>How long ago the process started, or null when the system does not say (no such
    /// process, no access to it).</summary>
    public static TimeSpan? AgeOf(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return DateTime.Now - p.StartTime;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { return null; }
    }

    /// <summary>Whether the process has ended. On Linux a process that has exited but that its
    /// parent (netcoredbg) has not reaped stays in /proc as a zombie: that counts as ended. When
    /// the system cannot tell (access denied), it never claims an end.</summary>
    public bool HasEnded()
    {
        if (_endedAtOpen) return true;
        if (_handle is not null)
        {
            try { return _handle.HasExited; }
            catch (InvalidOperationException) { return true; }
            catch (Win32Exception) { return false; } // cannot tell: never claim an end
        }
        return ReadStat(_pid) switch
        {
            { Gone: true } => true,
            { Stat: { } stat } => Ended(stat.State) || stat.StartTicks != _startTicks,
            _ => false, // cannot tell: never claim an end
        };
    }

    // Z: zombie (exited, not reaped); X: dead.
    static bool Ended(char state) => state is 'Z' or 'X';

    // Fields of /proc/<pid>/stat after the command name, which is in parentheses and may contain
    // spaces: the state is field 3 and the start time field 22 (proc(5)). Gone when there is no
    // such entry (or it vanished while being read); Stat null and not Gone when it cannot be read.
    static (bool Gone, (char State, string StartTicks)? Stat) ReadStat(int pid)
    {
        string stat;
        try { stat = File.ReadAllText($"/proc/{pid}/stat"); }
        catch (UnauthorizedAccessException) { return (false, null); }
        catch (IOException) { return (true, null); }
        int close = stat.LastIndexOf(')');
        if (close < 0) return (false, null);
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return fields.Length > 19 && fields[0].Length > 0 ? (false, (fields[0][0], fields[19])) : (false, null);
    }

    public void Dispose() => _handle?.Dispose();
}

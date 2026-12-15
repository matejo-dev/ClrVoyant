namespace ClrVoyant.Core;

/// <summary>Lifecycle state of a single debugged process.</summary>
public enum SessionState
{
    Starting,
    Running,
    Stopped,
    Exited,
    Faulted,
}

/// <summary>Where execution is currently stopped (breakpoint, step, exception).
/// <paramref name="StopId"/> names this stop: the session assigns it when the stop happens
/// (an engine reports a location without one). It is unique within the server process,
/// across sessions and restarts, so a value from another session or an earlier run can never
/// be mistaken for the current stop.</summary>
public sealed record StopLocation(
    string? File,
    int? Line,
    string? Reason,
    int? ThreadId,
    long? StopId = null);

/// <summary>Parameters to launch a debuggee. <paramref name="Env"/> is added to (and
/// overrides entries of) the environment the debuggee inherits from the server.</summary>
public sealed record LaunchRequest(
    string Program,
    string[]? Args = null,
    string? Cwd = null,
    bool StopAtEntry = false,
    IReadOnlyDictionary<string, string>? Env = null);

/// <summary>Public, serializable view of a session for tool responses.
/// <paramref name="Stop"/> is present only while the session is stopped: it is the current
/// stop, never an earlier one. <paramref name="ExitCode"/> is set once the debuggee has
/// exited and the debugger reported its exit code. <paramref name="CpuTimeMs"/> and
/// <paramref name="ReadAt"/> are filled by debug_status only: the processor time the debuggee
/// has used so far (user plus kernel, this process only, not its children), absent when it
/// cannot be read or the process has ended, and the server's UTC time of that read. Two reads
/// tell a process that is working (the CPU time grows) from one that waits.
/// <paramref name="Message"/> is set only when something needs explaining: an exit the debugger did
/// not report, or, in debug_launch's answer, a launch that had to be made twice.</summary>
public sealed record SessionInfo(
    string SessionId,
    int Pid,
    SessionState State,
    StopLocation? Stop,
    int? ExitCode = null,
    long? CpuTimeMs = null,
    DateTimeOffset? ReadAt = null,
    string? Message = null);

/// <summary>An event reported by a specific session through wait_for_any_stop: a stop
/// (<paramref name="State"/> Stopped, with <paramref name="Stop"/>), the process
/// exiting (Exited, with <paramref name="ExitCode"/> when known, and a <paramref name="Message"/>
/// when the debugger did not report it) or the debugger connection being lost (Faulted,
/// explained by <paramref name="Message"/>).</summary>
public sealed record SessionStop(
    string SessionId,
    StopLocation? Stop,
    SessionState State = SessionState.Stopped,
    int? ExitCode = null,
    string? Message = null);

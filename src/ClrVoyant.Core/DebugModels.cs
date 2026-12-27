namespace ClrVoyant.Core;

/// <summary>Kind of single-step requested.</summary>
public enum StepKind { Over, Into, Out }

/// <summary>A breakpoint to install in a source file.</summary>
// NOTE: DAP also defines hitCondition and logMessage. netcoredbg (3.1.3 and 3.2.0) reads neither: it
// ignores them without an error and stops on every hit, so they are not offered here.
public sealed record BreakpointRequest(
    int Line,
    string? Condition = null);

/// <summary>An installed breakpoint as reported by the engine.</summary>
public sealed record Breakpoint(
    int Id,
    bool Verified,
    string File,
    int Line);

/// <summary>A breakpoint on a method by name (no source line / file needed): the
/// debugger binds it from the PDB. <paramref name="FunctionName"/> is matched by
/// netcoredbg as <c>Method</c>, <c>Type.Method</c>, or <c>Namespace.Type.Method</c>.</summary>
public sealed record FunctionBreakpointRequest(
    string FunctionName,
    string? Condition = null);

/// <summary>An installed function breakpoint. Once bound, <paramref name="File"/> and
/// <paramref name="Line"/> are the source location it resolved to (when symbols map
/// one), or null when debugging without source.</summary>
public sealed record FunctionBreakpoint(
    int Id,
    bool Verified,
    string FunctionName,
    string? File,
    int? Line);

/// <summary>Result of a resume operation (continue / step): the resulting state
/// and, when stopped, where. When the process exited, <paramref name="ExitCode"/> is
/// its exit code (null if the debugger did not report one). <paramref name="Message"/>
/// explains a Faulted outcome (the debugger connection was lost), or an Exited one the debugger
/// did not report. <paramref name="TimedOut"/>
/// is true when the wait ended because the timeout passed, and absent otherwise, so a caller
/// can tell "nothing happened in that time" from any other answer without remembering the
/// timeout it asked for.</summary>
public sealed record StopOutcome(SessionState State, StopLocation? Stop, int? ExitCode = null, string? Message = null, bool? TimedOut = null);

/// <summary>How a debuggee ended, as an engine reports it once. <paramref name="ExitCode"/> is known
/// only when the debugger reported it. <paramref name="Source"/> says how the end became known.</summary>
public sealed record DebuggeeExit(int? ExitCode, ExitSource Source);

/// <summary>How a debuggee's end became known to the engine.</summary>
public enum ExitSource
{
    /// <summary>The debugger reported it (DAP 'exited' or 'terminated'), also when this server
    /// asked for the end.</summary>
    Debugger,
    /// <summary>The debugger never reported it: the engine saw the process gone on its own (#50).
    /// The only end that says the debugger failed to report something.</summary>
    ProcessWatch,
    /// <summary>This server ended the session (debug_stop, a restart, a failed start) and the
    /// debugger had reported no end by then. Nobody failed to report anything.</summary>
    SessionEnd,
}

/// <summary>A chunk of debuggee output as reported by the debugger. <paramref name="Category"/>
/// is the DAP output category (typically stdout or stderr; console for the debugger's
/// own messages).</summary>
public sealed record DebugOutput(string Category, string Text);

/// <summary>The captured tail of a session's debuggee output (get_output).
/// <paramref name="Truncated"/> is true when earlier output is not included, either
/// dropped by the capture cap or cut by the requested limit. <paramref name="ReadAt"/> is the
/// server's UTC time of this read; <paramref name="LastOutputAt"/> is when the server last
/// received stdout/stderr from the debuggee (absent if none since the launch or restart), so
/// the two together say how long the process has been silent. <paramref name="Message"/> is set
/// only when something about the state needs explaining (an exit the debugger did not report).</summary>
public sealed record SessionOutput(
    string Text, bool Truncated, SessionState State, int? ExitCode,
    DateTimeOffset ReadAt, DateTimeOffset? LastOutputAt, string? Message = null);

/// <summary>A running OS process, for discovery before debug_attach (e.g. finding
/// the app process inside a shared-PID-namespace POD).</summary>
public sealed record ProcessInfo(int Pid, int ParentPid, string Name, bool IsDotNet, string? CommandLine = null);

/// <summary>A method discovered in an assembly's metadata, for the no-source case:
/// <paramref name="FullName"/> (Namespace.Type.Method) is ready to pass to
/// set_function_breakpoint.</summary>
public sealed record MethodSymbol(string FullName, string DeclaringType, string Method);

public sealed record ThreadInfo(int Id, string Name);

public sealed record StackFrame(int Id, string Function, string? File, int? Line);

public sealed record Scope(string Name, int VariablesReference);

/// <summary>A variable as get_variables returns it. <paramref name="Address"/> is set for an object
/// read from the heap (see <see cref="HeapReference"/>): where it lives at this stop, which tells two
/// objects apart without running code. The debugger does not report one.</summary>
public sealed record Variable(string Name, string Value, string Type, int VariablesReference, string? Address = null);

public sealed record EvaluateResult(string Result, string Type, int VariablesReference);

public sealed record ExceptionInfo(string TypeName, string Description, string? Details);

/// <summary>A managed Task discovered on the heap (read with ClrMD).
/// <paramref name="TaskId"/> is <c>Task.Id</c> once the runtime has assigned it, which it does only
/// when something first reads it; null before that.
/// <paramref name="AsyncMethod"/> is the method whose async state machine this Task is, when its
/// name could be recovered; <paramref name="AsyncType"/> is the type that method, or the async
/// lambda, is written in, which tells apart two methods of the same name in different types.
/// <paramref name="Continuation"/> is the type of what runs when it
/// completes. <paramref name="StopId"/> is the stop whose heap it was read from: its
/// <paramref name="Address"/> means this Task only at that stop. <paramref name="VariablesReference"/>
/// expands, with get_variables at the same stop, into the async method's <c>this</c>, parameters and
/// hoisted locals, or into the fields of any other Task (0 until the session issues it).</summary>
public sealed record TaskInfo(
    long? TaskId,
    string Address,
    string Status,
    string TypeName,
    string? AsyncMethod,
    string? AsyncType,
    string? Continuation,
    long StopId,
    int VariablesReference = 0);

/// <summary>A node in the async await/continuation graph.
/// <paramref name="Awaiting"/> are the addresses of Tasks this state machine is parked on; when it
/// is empty, <paramref name="AwaitingEmptyReason"/> says why (one of <see cref="WaitReasons"/>),
/// with <paramref name="AwaiterType"/> and <paramref name="AwaitedObjectType"/> when the awaiter
/// holds something other than a Task. <paramref name="ContinuationAddress"/> is the Task resumed
/// when this one completes; when it is absent, <paramref name="NoContinuationReason"/> says why,
/// with <paramref name="ContinuationType"/> when the continuation is not a Task.
/// <paramref name="AsyncMethod"/> and <paramref name="AsyncType"/> are as on <see cref="TaskInfo"/>.
/// <paramref name="StopId"/> is the stop whose heap it was read from: the addresses mean these
/// Tasks only at that stop. <paramref name="ChainEnd"/> is set on the last node of an async call
/// stack only: why the walk stopped there. <paramref name="VariablesReference"/> is as on
/// <see cref="TaskInfo"/>.</summary>
public sealed record AsyncNode(
    string Address,
    string Status,
    string? AsyncMethod,
    string? AsyncType,
    string TypeName,
    IReadOnlyList<string> Awaiting,
    string? ContinuationAddress,
    long StopId,
    string? AwaitingEmptyReason,
    string? AwaiterType,
    string? AwaitedObjectType,
    string? NoContinuationReason,
    string? ContinuationType,
    string? ChainEnd = null,
    int VariablesReference = 0);

/// <summary>
/// The closed set of reasons the async tools give for what they did not find. A reason other
/// than <see cref="Unknown"/> is given only when the data that shows it was read: anything
/// that could not be read is <see cref="Unknown"/>, never an empty list on its own.
/// </summary>
public static class WaitReasons
{
    // Why `awaiting` is empty.

    /// <summary>The state machine was read and is not suspended at an await: it is running,
    /// has not started, or has finished.</summary>
    public const string NotSuspended = "notSuspended";
    /// <summary>Suspended at an await whose awaiter holds no Task (a ValueTask backed by
    /// another object, or a custom awaiter).</summary>
    public const string AwaiterHoldsNoTask = "awaiterHoldsNoTask";
    /// <summary>The Task is not an async method's state machine (a TaskCompletionSource's Task,
    /// a Task.Delay, a WhenAll, ...): it awaits nothing itself.</summary>
    public const string NotAStateMachine = "notAStateMachine";

    // Why `continuationAddress` is absent (and, as chainEnd, why an async call stack ends).

    /// <summary>Nothing is registered to run when the Task completes.</summary>
    public const string None = "none";
    /// <summary>What runs on completion is not a Task, for example a thread blocked in
    /// Wait or GetResult, or a callback.</summary>
    public const string NotATask = "notATask";
    /// <summary>Several continuations are registered.</summary>
    public const string Several = "several";
    /// <summary>The Task has completed: its continuations have already been run.</summary>
    public const string Completed = "completed";

    /// <summary>As chainEnd only: the next Task is already in the chain.</summary>
    public const string AlreadyVisited = "alreadyVisited";

    /// <summary>The data could not be read, so nothing is claimed.</summary>
    public const string Unknown = "unknown";
}

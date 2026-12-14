using ClrVoyant.Core;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// Assertions on where a real debuggee ended up that, when they fail, say what the session knows
/// about why. A bare state comparison reports only "Expected: Stopped, Actual: Exited": the exit
/// code, the result's message and what the process printed before it ended are lost, and on a CI
/// runner the run cannot be repeated to look.
/// </summary>
static class StopAssert
{
    const int OutputTail = 4000;

    /// <summary>The target stopped (at a breakpoint, a step, an exception or a pause).</summary>
    public static void Stopped(SessionManager mgr, StopOutcome outcome, string? sessionId = null)
    {
        if (outcome.State != SessionState.Stopped)
            Assert.Fail($"Expected the target Stopped, but it is {outcome.State}.{Describe(mgr, outcome, sessionId)}");
    }

    /// <summary>The target exited with <paramref name="exitCode"/>.</summary>
    public static void ExitedWith(int exitCode, SessionManager mgr, StopOutcome outcome, string? sessionId = null)
    {
        if (outcome.State != SessionState.Exited || outcome.ExitCode != exitCode)
            Assert.Fail($"Expected the target Exited with code {exitCode}, but it is {outcome.State}" +
                $"{(outcome.ExitCode is { } code ? $" with code {code}" : "")}.{Describe(mgr, outcome, sessionId)}");
    }

    static string Describe(SessionManager mgr, StopOutcome outcome, string? sessionId)
    {
        var lines = new List<string>();
        if (outcome.ExitCode is { } exitCode) lines.Add($"exit code: {exitCode}");
        if (outcome.TimedOut == true) lines.Add("the wait timed out");
        if (outcome.Message is { } message) lines.Add($"message: {message}");
        try
        {
            var output = LifecycleTools.GetOutput(mgr, sessionId, OutputTail);
            lines.Add(output.Text.Length == 0
                ? "debuggee output: (none captured)"
                : $"debuggee output{(output.Truncated ? $" (last {OutputTail} characters)" : "")}:\n{output.Text}");
        }
        catch (Exception e)
        {
            lines.Add($"debuggee output: could not be read ({e.GetType().Name}: {e.Message})");
        }
        return "\n" + string.Join("\n", lines);
    }
}

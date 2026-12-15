using ClrVoyant.Core;
using ClrVoyant.Tests.Fakes;

namespace ClrVoyant.Tests;

/// <summary>
/// What a session tells the agent when the engine reports an end netcoredbg did not report (#50):
/// Exited, exit code unknown, and a message that says so and what to do, everywhere the state is
/// read; and the exit code, if netcoredbg reports it after all.
/// </summary>
public class SessionUnreportedExitTests
{
    const string Unreported = "netcoredbg did not report the exit";

    static (FakeDebugEngine, Session) Running()
    {
        var fake = new FakeDebugEngine { State = SessionState.Running, Pid = 4242 };
        return (fake, new Session("s1", fake));
    }

    [Fact]
    public async Task A_waiting_continue_returns_the_unreported_exit_with_its_message()
    {
        var (fake, s) = Running();
        fake.StopOnResume = null;

        var resume = s.ContinueAsync(null, TimeSpan.FromSeconds(30));
        await fake.ResumeCalledAsync();
        fake.RaiseExited(null, ExitSource.ProcessWatch);
        var outcome = await resume.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SessionState.Exited, outcome.State);
        Assert.Null(outcome.ExitCode);
        Assert.Contains(Unreported, outcome.Message);
        Assert.Contains("4242", outcome.Message);
        Assert.Contains("debug_stop", outcome.Message);
    }

    // An end this server causes (debug_stop while a continue waits) is not netcoredbg's failure:
    // nothing about netcoredbg is said, anywhere the state is read (#66).
    [Fact]
    public async Task An_end_the_server_caused_says_nothing_about_netcoredbg()
    {
        var (fake, s) = Running();
        fake.StopOnResume = null;

        var resume = s.ContinueAsync(null, TimeSpan.FromSeconds(30));
        await fake.ResumeCalledAsync();
        await fake.TerminateAsync(terminateDebuggee: true); // what ending the session does
        var outcome = await resume.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(SessionState.Exited, outcome.State);
        Assert.Null(outcome.Message);
        Assert.Null(s.ToInfo().Message);
        Assert.Null(s.GetOutput(100).Message);
    }

    [Fact]
    public void Status_and_output_carry_the_message_and_a_spontaneous_exit_carries_it_too()
    {
        var (fake, s) = Running();
        SessionStop? spontaneous = null;
        s.SpontaneousStop += (_, stop, _) => spontaneous = stop;

        fake.RaiseExited(null, ExitSource.ProcessWatch);

        var info = s.ToInfo();
        Assert.Equal(SessionState.Exited, info.State);
        Assert.Null(info.ExitCode);
        Assert.Contains(Unreported, info.Message);
        Assert.Contains(Unreported, s.GetOutput(100).Message);
        Assert.Contains(Unreported, spontaneous!.Message);
        Assert.DoesNotContain("crash", info.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_late_exit_code_is_kept_and_clears_the_message()
    {
        var (fake, s) = Running();
        int spontaneous = 0;
        s.SpontaneousStop += (_, _, _) => spontaneous++;

        fake.RaiseExited(null, ExitSource.ProcessWatch);
        fake.RaiseLateExitCode(5);

        Assert.Equal(5, s.ExitCode);
        Assert.Equal(5, s.ToInfo().ExitCode);
        Assert.Null(s.ToInfo().Message);
        Assert.Null(s.GetOutput(100).Message);
        Assert.Equal(1, spontaneous); // the late code is not a second end
    }

    [Fact]
    public void An_exit_the_debugger_reported_has_no_message()
    {
        var (fake, s) = Running();

        fake.RaiseExited(3);

        Assert.Equal(3, s.ToInfo().ExitCode);
        Assert.Null(s.ToInfo().Message);
    }
}

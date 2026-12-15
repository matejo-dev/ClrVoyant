using ClrVoyant.Core;
using ClrVoyant.Tests.Fakes;

namespace ClrVoyant.Tests;

/// <summary>
/// What a session reports never pairs a new state with old details (#66). An engine publishes a
/// state (a stop, the end, a lost debugger) just before it raises the event that carries the
/// details, so a read in between must not say Exited with no exit code and no message, nor Stopped
/// with the previous stop. Here the fake engine is left in that moment: its state set, its event
/// not raised yet.
/// </summary>
public class SessionReportedStateTests
{
    static (FakeDebugEngine, Session) Running()
    {
        var fake = new FakeDebugEngine { State = SessionState.Running, Pid = 4242 };
        return (fake, new Session("s1", fake));
    }

    [Fact]
    public void An_end_the_engine_has_published_but_not_yet_raised_still_reads_as_running()
    {
        var (fake, s) = Running();

        fake.State = SessionState.Exited; // published; the event with the details comes next

        var info = s.ToInfo();
        Assert.Equal(SessionState.Running, info.State);
        Assert.Equal(SessionState.Running, s.GetOutput(100).State);

        fake.RaiseExited(null, ExitSource.ProcessWatch);

        info = s.ToInfo();
        Assert.Equal(SessionState.Exited, info.State);
        Assert.Contains("netcoredbg did not report the exit", info.Message); // the end and its details together
    }

    [Fact]
    public async Task A_new_stop_the_engine_has_published_but_not_yet_raised_does_not_show_the_previous_stop()
    {
        var (fake, s) = Running();
        fake.RaiseStopped(new StopLocation("F.cs", 10, "breakpoint", 1));
        var first = s.ToInfo().Stop;
        Assert.NotNull(first);

        fake.StopOnResume = null; // resumes and keeps running
        var resumed = await s.ContinueAsync(null, TimeSpan.FromMilliseconds(50));
        Assert.True(resumed.TimedOut);
        fake.State = SessionState.Stopped; // a second stop, published; its event comes next

        var info = s.ToInfo();
        Assert.Equal(SessionState.Running, info.State);
        Assert.Null(info.Stop); // not the first stop, as if it were current
        Assert.Throws<InvalidOperationException>(s.EnsureStopped);

        fake.RaiseStopped(new StopLocation("F.cs", 20, "breakpoint", 1));

        info = s.ToInfo();
        Assert.Equal(SessionState.Stopped, info.State);
        Assert.Equal(20, info.Stop!.Line);
        Assert.NotEqual(first.StopId, info.Stop.StopId);
    }

    [Fact]
    public async Task A_resume_the_engine_refuses_leaves_the_session_at_its_stop()
    {
        var (fake, s) = Running();
        fake.RaiseStopped(new StopLocation("F.cs", 10, "breakpoint", 1));
        var stop = s.ToInfo().Stop;
        fake.ResumeFailure = new InvalidOperationException("refused");

        await Assert.ThrowsAsync<InvalidOperationException>(() => s.ContinueAsync(null, TimeSpan.FromSeconds(5)));

        var info = s.ToInfo();
        Assert.Equal(SessionState.Stopped, info.State);
        Assert.Equal(stop, info.Stop);
        s.EnsureStopped();
    }
}

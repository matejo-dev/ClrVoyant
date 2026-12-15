using System.Diagnostics;
using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>What debug_launch says when the program cannot be debugged, against the real engine.
/// netcoredbg accepts a program that does not exist (the launch is reported as successful),
/// and it abandons a launch whose runtime does not reach it within 5 s with a bare 0x80004005.</summary>
[Trait("Category", "Integration")]
public class LaunchErrorTests
{
    [Fact]
    public async Task A_program_that_does_not_exist_is_an_error_and_starts_nothing()
    {
        string missing = Path.Combine(Path.GetTempPath(), $"clrvoyant-missing-{Guid.NewGuid():N}", "app.dll");
        await using var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));

        var ex = await Assert.ThrowsAsync<FileNotFoundException>(() => LifecycleTools.DebugLaunch(mgr, missing));

        Assert.Contains("does not exist; nothing was launched", ex.Message);
        Assert.Empty(LifecycleTools.ListSessions(mgr));
    }

    [Fact]
    public async Task A_file_that_is_not_a_dotnet_program_is_abandoned_twice_5_s_each_and_the_error_says_why()
    {
        string notAProgram = Path.Combine(Path.GetTempPath(), $"clrvoyant-not-a-program-{Guid.NewGuid():N}.dll");
        File.WriteAllText(notAProgram, "not a .NET assembly");
        try
        {
            await using var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));
            var clock = Stopwatch.StartNew();

            var ex = await Assert.ThrowsAsync<LaunchAbandonedException>(() => LifecycleTools.DebugLaunch(mgr, notAProgram));

            Assert.StartsWith(DapEngine.StartupTimeoutMessage, ex.Message);
            Assert.Contains("0x80004005", ex.Message);
            Assert.Contains("made twice", ex.Message); // a launch abandoned at the limit is made once more
            Assert.True(clock.Elapsed >= TimeSpan.FromSeconds(9), $"abandoned after {clock.Elapsed}, before two of netcoredbg's 5 s waits");
            Assert.Empty(LifecycleTools.ListSessions(mgr));
        }
        finally { File.Delete(notAProgram); }
    }
}

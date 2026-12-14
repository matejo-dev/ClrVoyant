using System.Diagnostics;
using ClrVoyant.Server;
using ModelContextProtocol.Client;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// A stdio server ends by itself when its client closes stdin: that is how an MCP client shuts it
/// down. The end of input has to reach the SDK's transport through the server's own stdin reader
/// (#54), and the host then stops and ends what it launched. Asserted before the test helper's
/// dispose, whose kill after 5 s would otherwise hide a server that no longer exits.
/// </summary>
[Trait("Category", "Integration")]
public class StdioServerLifetimeTests
{
    static readonly TimeSpan Bound = TimeSpan.FromSeconds(30);

    // What a client does when it closes: drop the connection, then close the server's stdin.
    static async Task CloseLikeAClientAsync(StdioServer server, McpClient client)
    {
        await client.DisposeAsync();
        try { server.Process.StandardInput.Close(); } catch (ObjectDisposedException) { /* the client closed it */ }
    }

    static async Task AssertExitsOnItsOwnAsync(Process server)
    {
        try { await server.WaitForExitAsync().WaitAsync(Bound); }
        catch (TimeoutException) { Assert.Fail($"the server did not exit within {Bound.TotalSeconds:0} s of its stdin closing"); }
        Assert.Equal(0, server.ExitCode);
    }

    [Fact]
    public async Task Closing_stdin_ends_an_idle_server()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var server = new StdioServer("dotnet", [TestPaths.ServerDll]);
        var client = await server.ConnectAsync(cts.Token);

        await CloseLikeAClientAsync(server, client);

        await AssertExitsOnItsOwnAsync(server.Process);
    }

    [Fact]
    public async Task Closing_stdin_ends_the_server_netcoredbg_and_the_program_it_launched()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var server = new StdioServer("dotnet", [TestPaths.ServerDll]);
        var client = await server.ConnectAsync(cts.Token);
        var launch = await client.CallToolAsync("debug_launch",
            new Dictionary<string, object?> { ["program"] = TestPaths.SampleAppDll }, cancellationToken: cts.Token);
        Assert.True(launch.IsError != true);
        var (engine, _, engineEntry) = ServerKilledTests.FindEngineAndServer();
        using var _e = engine;
        using var debuggee = Process.GetProcessById(
            ProcessLister.Enumerate().Single(p => p.ParentPid == engineEntry.Pid).Pid);

        await CloseLikeAClientAsync(server, client);

        await AssertExitsOnItsOwnAsync(server.Process);
        Assert.True(ServerKilledTests.Ends(engine, out string engineSeen), $"netcoredbg outlived the server ({engineSeen})");
        Assert.True(ServerKilledTests.Ends(debuggee, out string debuggeeSeen), $"the launched program outlived the server ({debuggeeSeen})");
    }
}

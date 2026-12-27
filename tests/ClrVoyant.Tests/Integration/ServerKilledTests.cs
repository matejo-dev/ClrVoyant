using System.Diagnostics;
using ClrVoyant.Server;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// What is left behind when the MCP client kills the server instead of closing it (a crashed or
/// force-quit client). Nothing in this code base handles it: it holds because netcoredbg, reading
/// its debug protocol from the server's pipe, exits when the pipe closes and takes the debuggee it
/// launched with it. That is the behaviour of a third-party binary, so it is pinned here, against the
/// real server and the real engine, instead of being assumed: a netcoredbg update that stopped doing
/// it would leave orphaned debuggees (still holding ports and files) behind every killed client.
/// It does not hold while the program is still starting: see <see cref="WaitUntilStartedAsync"/>.
/// A process the server merely attached to is not the server's to kill, and must survive.
/// </summary>
[Trait("Category", "Integration")]
public class ServerKilledTests
{
    const int BoundMs = 30_000;

    static StdioServer StartServer() => new("dotnet", [TestPaths.ServerDll]);

    /// <summary>The engine the server just started: the netcoredbg that lives in the server's own build
    /// output (not the one the other tests use), and its parent, the server. Both exist as soon as a
    /// session has been started, and there is exactly one of each because tests run one at a time.</summary>
    internal static (Process engine, Process server, ProcessEntry engineEntry) FindEngineAndServer()
    {
        string serverDir = Path.GetDirectoryName(TestPaths.ServerDll)!;
        var table = ProcessLister.Enumerate(includeCommandLine: true).ToList();
        var engineEntry = table.Single(p => p.Name?.StartsWith("netcoredbg", StringComparison.OrdinalIgnoreCase) == true
            && p.CommandLine?.Contains(serverDir, StringComparison.Ordinal) == true);
        return (Process.GetProcessById(engineEntry.Pid), Process.GetProcessById(engineEntry.ParentPid), engineEntry);
    }

    [Fact]
    public async Task Killing_the_server_ends_netcoredbg_and_the_debuggee_it_launched()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var mcp = StartServer();
        await using var client = await mcp.ConnectAsync(cts.Token);
        var launch = await client.CallToolAsync("debug_launch",
            new Dictionary<string, object?> { ["program"] = TestPaths.SampleAppDll }, cancellationToken: cts.Token);
        Assert.True(launch.IsError != true);

        var (engine, server, engineEntry) = FindEngineAndServer();
        using var _e = engine;
        using var _s = server;
        // The debuggee is netcoredbg's child.
        using var debuggee = Process.GetProcessById(
            ProcessLister.Enumerate().Single(p => p.ParentPid == engineEntry.Pid).Pid);

        await WaitUntilStartedAsync(client, cts.Token);
        server.Kill(); // hard: no shutdown handlers run
        Assert.True(server.WaitForExit(BoundMs));

        Assert.True(Ends(engine, out string engineSeen), $"netcoredbg outlived the server ({engineSeen})");
        Assert.True(Ends(debuggee, out string debuggeeSeen), $"the launched debuggee outlived the server ({debuggeeSeen})");
    }

    /// <summary>Wait until SampleApp has reached its main loop.
    /// NOTE: this keeps out a known gap (#82) that only netcoredbg can close. When its input closes
    /// within about 0.1 s of a launch, while the program is still loading its assemblies, netcoredbg
    /// sometimes crashes (SIGSEGV) or exits with code 0 without ending the program. Measured on
    /// linux-x64 without this server: 5 of 850 with 3.1.3-1062 and 2 of 330 with 3.2.0-1092; 0 of 150
    /// between 1 and 3 s after the launch. The server cannot make up for it: it is the process that
    /// was killed.</summary>
    static async Task WaitUntilStartedAsync(McpClient client, CancellationToken ct)
    {
        while (true)
        {
            var output = await client.CallToolAsync("get_output", cancellationToken: ct);
            if (output.Content.OfType<TextContentBlock>().Any(t => t.Text.Contains("tick 1 ", StringComparison.Ordinal))) return;
            await Task.Delay(50, ct);
        }
    }

    /// <summary>Whether <paramref name="p"/>, which is not this test's child, ends within the bound.
    /// On Linux a process that has ended stays a zombie until its parent reaps it, and
    /// <see cref="Process.WaitForExit(int)"/> on a process that is not the caller's child cannot tell a
    /// zombie from a live process. A zombie runs nothing and holds no port or file, which is what this
    /// test is about, so it counts as ended. <paramref name="seen"/> says what /proc showed last, so a
    /// failure tells a live orphan from anything else.</summary>
    internal static bool Ends(Process p, out string seen)
    {
        var bound = Stopwatch.StartNew();
        while (!HasEnded(p, out seen))
        {
            if (bound.ElapsedMilliseconds > BoundMs) return false;
            Thread.Sleep(100);
        }
        return true;
    }

    /// <summary>Whether <paramref name="p"/> has ended now: exited, gone, or a zombie on Linux.</summary>
    internal static bool HasEnded(Process p, out string seen)
    {
        if (p.HasExited) { seen = "exited"; return true; }
        seen = ProcStatus(p.Id);
        return seen.StartsWith("gone", StringComparison.Ordinal) || seen.StartsWith("State: Z", StringComparison.Ordinal);
    }

    // The State and PPid lines of /proc/<pid>/status on Linux, "gone" when it no longer exists,
    // and "no /proc" elsewhere (Windows has no zombies: an exited process is reported as exited).
    static string ProcStatus(int pid)
    {
        if (!OperatingSystem.IsLinux()) return "no /proc";
        try
        {
            var lines = File.ReadAllLines($"/proc/{pid}/status");
            return string.Join(", ", lines.Where(l => l.StartsWith("State:", StringComparison.Ordinal) || l.StartsWith("PPid:", StringComparison.Ordinal))
                .Select(l => string.Join(' ', l.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))));
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or IOException) { return "gone"; }
    }

    [Fact]
    public async Task Killing_the_server_leaves_a_process_it_only_attached_to_running()
    {
        var psi = new ProcessStartInfo("dotnet") { UseShellExecute = false, RedirectStandardOutput = true };
        psi.ArgumentList.Add(TestPaths.SampleAppDll);
        using var external = Process.Start(psi)!;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            await using var mcp = StartServer();
            await using var client = await mcp.ConnectAsync(cts.Token);
            var attach = await client.CallToolAsync("debug_attach",
                new Dictionary<string, object?> { ["pid"] = external.Id }, cancellationToken: cts.Token);
            Assert.True(attach.IsError != true);

            var (engine, server, _) = FindEngineAndServer();
            using var _e = engine;
            using var _s = server;
            server.Kill();
            Assert.True(server.WaitForExit(BoundMs));
            Assert.True(Ends(engine, out string engineSeen), $"netcoredbg outlived the server ({engineSeen})");

            Assert.False(external.HasExited, "killing the server took down a process it had only attached to");
        }
        finally
        {
            try { external.Kill(entireProcessTree: true); } catch { /* already gone */ }
        }
    }
}

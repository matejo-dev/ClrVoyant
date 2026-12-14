using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// The stdio server reads stdin on a thread of its own, not on the thread pool (#54). The SDK's stdio
/// transport awaits a read on the console stream, which neither OS reads asynchronously: a pool
/// worker stays blocked in it for the server's whole life. Seen from inside the real server, idle
/// after the handshake, with the debugger this repository ships: attach, pause, and find which
/// thread is in the console read.
/// </summary>
[Trait("Category", "Integration")]
public class StdioTransportThreadTests
{
    [Fact]
    public async Task An_idle_stdio_server_reads_stdin_on_its_own_thread_not_on_the_thread_pool()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await using var server = new StdioServer("dotnet", [TestPaths.ServerDll]);
        await using var client = await server.ConnectAsync(cts.Token);

        var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));
        try
        {
            await LifecycleTools.DebugAttach(mgr, server.Process.Id, cts.Token);
            await ExecutionTools.Pause(mgr, cancellationToken: cts.Token);
            Assert.IsType<SessionStop>(await ExecutionTools.WaitForAnyStop(mgr, 20000, cts.Token));

            var inConsoleRead = new List<string>();
            var stacks = new System.Text.StringBuilder();
            foreach (var thread in await InspectionTools.GetThreads(mgr, cancellationToken: cts.Token))
            {
                var frames = await InspectionTools.GetCallstack(mgr, thread.Id, levels: 60, cancellationToken: cts.Token);
                stacks.Append($"\n{thread.Name}:").AppendJoin("", frames.Select(f => $"\n  {f.Function}"));
                // The console read: WindowsConsoleStream.Read on Windows; on Linux UnixConsoleStream.Read,
                // which an optimized build shows as the ConsolePal.Read it calls.
                if (frames.Any(f => f.Function.Contains("ConsoleStream.Read", StringComparison.Ordinal)
                    || f.Function.Contains("ConsolePal.Read", StringComparison.Ordinal)))
                    inConsoleRead.Add(thread.Name);
            }
            Assert.True(inConsoleRead.SequenceEqual(["MCP stdin reader"]),
                $"Threads in a console read: [{string.Join(", ", inConsoleRead)}]; expected only 'MCP stdin reader'. Every thread:{stacks}");
        }
        finally
        {
            // Detach: the server is ended by its own dispose.
            foreach (var s in mgr.List())
                try { await LifecycleTools.DebugStop(mgr, s.SessionId); } catch { /* best effort */ }
        }
    }
}

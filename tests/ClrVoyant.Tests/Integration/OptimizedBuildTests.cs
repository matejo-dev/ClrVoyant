using System.Diagnostics;
using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// Pins down the "optimized builds break debugging" assumption. netcoredbg disables
/// JIT optimization on module load, so an assembly compiled with optimizations ON —
/// as long as it ships a PDB — still binds line breakpoints at the right line and
/// exposes live locals. We build SampleApp with Optimize=true (overriding the
/// sample's debug-friendly default) and drive a real loop to prove it. This is the
/// regression guard behind the README's "PDB is what matters, not Debug-vs-Release".
/// </summary>
[Trait("Category", "Integration")]
public sealed class OptimizedBuildTests
{
    [Fact]
    public async Task Optimized_build_with_pdb_binds_line_breakpoint_and_exposes_locals()
    {
        string outDir = Path.Combine(Path.GetTempPath(), $"clrvoyant-opt-{Guid.NewGuid():N}");
        string csproj = Path.Combine(TestPaths.RepoRoot, "samples", "SampleApp", "SampleApp.csproj");
        var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));
        try
        {
            await BuildOptimizedAsync(csproj, outDir);
            string dll = Path.Combine(outDir, "SampleApp.dll");
            Assert.True(File.Exists(Path.ChangeExtension(dll, ".pdb")), "optimized build must still ship a PDB");

            await LifecycleTools.DebugLaunch(mgr, dll);
            // Source breakpoint resolved by content (so it tracks the marker line).
            var bp = await BreakpointTools.SetBreakpoint(mgr, TestPaths.SampleAppSrc, content: "int offset = squared + 7;");
            Assert.True(bp.Verified, "line breakpoint must bind on the optimized build");

            var stop = await ExecutionTools.Continue(mgr, null, 20000);
            StopAssert.Stopped(mgr, stop);
            Assert.Equal(bp.Line, stop.Stop!.Line);

            // Locals survive optimization here (they are all used): names + values readable.
            var frames = await InspectionTools.GetCallstack(mgr, null, 0, 1);
            var scopes = await InspectionTools.GetScopes(mgr, frames[0].Id);
            var locals = (await InspectionTools.GetVariables(mgr, scopes[0].VariablesReference)).Items;
            Assert.Contains(locals, v => v.Name == "n");
            Assert.Contains(locals, v => v.Name == "squared");
        }
        finally
        {
            foreach (var s in mgr.List()) { try { await mgr.StopAsync(s.SessionId); } catch { } }
            await mgr.DisposeAsync();
            try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>In an optimized build the async state machines are structs inside their boxes.
    /// The wait chains of the sample read at the breakpoint, as in the unoptimized build.</summary>
    [Fact]
    public async Task Optimized_build_wait_chains_as_read_at_the_breakpoint()
    {
        string outDir = Path.Combine(Path.GetTempPath(), $"clrvoyant-opt-{Guid.NewGuid():N}");
        string csproj = Path.Combine(TestPaths.RepoRoot, "samples", "SampleApp", "SampleApp.csproj");
        var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));
        using var inspector = new ClrVoyant.Inspection.TaskInspector();
        try
        {
            await BuildOptimizedAsync(csproj, outDir);
            await LifecycleTools.DebugLaunch(mgr, Path.Combine(outDir, "SampleApp.dll"));
            await BreakpointTools.SetBreakpoint(mgr, TestPaths.SampleAppSrc, content: "int offset = squared + 7;");
            StopAssert.Stopped(mgr, await ExecutionTools.Continue(mgr, null, 20000));

            var graph = (await TaskTools.GetAsyncGraph(mgr, inspector)).Items;
            AsyncNode Node(string marker) => Assert.Single(graph, n => n.TypeName.Contains(marker, StringComparison.Ordinal));

            Assert.Equal(WaitReasons.NotSuspended, Node("<<Main>$>d__").AwaitingEmptyReason);
            Assert.Single(Node("g__SlowWait|").Awaiting);
            Assert.Equal(WaitReasons.AwaiterHoldsNoTask, Node("g__ReadOne|").AwaitingEmptyReason);
            Assert.All(graph.Where(n => n.TypeName.Contains("g__AwaitOther|", StringComparison.Ordinal)), n => Assert.Single(n.Awaiting));
            // Never a bare empty list: every node either awaits a Task or says why not.
            Assert.All(graph, n => Assert.True(n.Awaiting.Count > 0 || n.AwaitingEmptyReason is not null, n.Address));
        }
        finally
        {
            foreach (var s in mgr.List()) { try { await mgr.StopAsync(s.SessionId); } catch { } }
            await mgr.DisposeAsync();
            try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
        }
    }

    /// <summary>A suspended async method's state reads from its Task in an optimized build too,
    /// where the state machine is a struct stored inside its box (ADR-0014). The compiler hoists
    /// only what lives across an await there: the parameters, <c>this</c> and <c>unit</c> do.</summary>
    [Fact]
    public async Task Optimized_build_async_state_reads_from_the_task()
    {
        string outDir = Path.Combine(Path.GetTempPath(), $"clrvoyant-opt-{Guid.NewGuid():N}");
        string csproj = Path.Combine(TestPaths.RepoRoot, "samples", "SampleApp", "SampleApp.csproj");
        using var inspector = new ClrVoyant.Inspection.TaskInspector();
        var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg), inspector);
        try
        {
            await BuildOptimizedAsync(csproj, outDir);
            await LifecycleTools.DebugLaunch(mgr, Path.Combine(outDir, "SampleApp.dll"));
            await BreakpointTools.SetBreakpoint(mgr, TestPaths.SampleAppSrc, content: "int offset = squared + 7;");
            StopAssert.Stopped(mgr, await ExecutionTools.Continue(mgr, null, 20000));

            var task = Assert.Single((await TaskTools.ListTasks(mgr, inspector, status: "WaitingForActivation", max: 1000)).Items,
                t => t.AsyncMethod == "PriceAsync");
            var locals = (await InspectionTools.GetVariables(mgr, task.VariablesReference)).Items;
            Assert.Equal("this", locals[0].Name);
            Assert.Equal("\"SKU-1\"", locals.Single(v => v.Name == "sku").Value);
            Assert.Equal("12.5", locals.Single(v => v.Name == "unit").Value);
            Assert.Contains((await InspectionTools.GetVariables(mgr, locals[0].VariablesReference)).Items, v => v.Name == "_misses");
        }
        finally
        {
            foreach (var s in mgr.List()) { try { await mgr.StopAsync(s.SessionId); } catch { } }
            await mgr.DisposeAsync();
            try { Directory.Delete(outDir, recursive: true); } catch { /* best effort */ }
        }
    }

    static async Task BuildOptimizedAsync(string csproj, string outDir)
    {
        // -p:Optimize=true overrides the sample's <Optimize>false>; keep a portable PDB.
        var psi = new ProcessStartInfo("dotnet",
            $"build \"{csproj}\" -c Release -f {TestPaths.DefaultTfm} -p:Optimize=true -p:DebugType=portable -p:DebugSymbols=true -o \"{outDir}\" --nologo")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var p = Process.Start(psi)!;
        var outp = ChildPipes.ReadToEnd(p.StandardOutput, "dotnet build stdout reader");
        var err = ChildPipes.ReadToEnd(p.StandardError, "dotnet build stderr reader");
        try { await p.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
        catch (TimeoutException) { try { p.Kill(true); } catch { } throw new TimeoutException("optimized build timed out"); }
        if (p.ExitCode != 0)
            throw new InvalidOperationException($"optimized build failed (exit {p.ExitCode}):\n{await outp}\n{await err}");
    }
}

using System.Diagnostics;
using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Inspection;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// Reading a suspended async method's state from its Task (ADR-0014), against SampleApp's
/// <c>PriceCache.PriceAsync</c>, which is parked on a Task that never completes: no thread has a
/// frame in it, so only the heap holds its parameters, its hoisted local and its <c>this</c>.
/// </summary>
[Trait("Category", "Integration")]
public sealed class HeapVariablesTests
{
    // State machine layouts come from the compiler, but ClrMD reads them through each runtime's
    // type system: run it against every runtime the server claims to debug.
    [TargetRuntimeTheory, AllTargetRuntimes]
    public async Task A_suspended_async_method_shows_its_parameters_locals_and_this(string tfm)
    {
        using var inspector = new TaskInspector();
        var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg), inspector);
        try
        {
            await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDllFor(tfm));
            await BreakpointTools.SetBreakpoint(mgr, TestPaths.SampleAppSrc, TestPaths.BreakpointLine);
            Assert.Equal(SessionState.Stopped, (await ExecutionTools.Continue(mgr, null, 30000)).State);

            await AssertPriceAsyncStateAsync(mgr, inspector);
        }
        finally { await Cleanup(mgr); }
    }

    // The case a hang in production leaves: the process was not started under the debugger, and
    // it is not restarted. Attach, pause, and read the same state.
    [Fact]
    public async Task The_same_state_is_read_from_an_attached_process()
    {
        var proc = Process.Start(new ProcessStartInfo("dotnet", $"\"{TestPaths.SampleAppDll}\"")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
        })!;
        using var inspector = new TaskInspector();
        var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg), inspector);
        try
        {
            // The sample parks its waits, then prints its pid: after that line, PriceAsync is suspended.
            string? line;
            while ((line = await proc.StandardOutput.ReadLineAsync()) is not null && !line.StartsWith("SampleApp PID=", StringComparison.Ordinal)) { }
            Assert.NotNull(line);

            await LifecycleTools.DebugAttach(mgr, proc.Id);
            await ExecutionTools.Pause(mgr);
            var stop = await ExecutionTools.WaitForAnyStop(mgr, 20000);
            Assert.IsType<SessionStop>(stop);

            await AssertPriceAsyncStateAsync(mgr, inspector);
        }
        finally
        {
            await Cleanup(mgr);
            try { if (!proc.HasExited) proc.Kill(true); } catch { }
        }
    }

    static async Task AssertPriceAsyncStateAsync(SessionManager mgr, TaskInspector inspector)
    {
        var waiting = (await TaskTools.ListTasks(mgr, inspector, status: "WaitingForActivation", max: 1000)).Items;
        var task = Assert.Single(waiting, t => t.AsyncMethod == "PriceAsync");
        Assert.NotEqual(0, task.VariablesReference);

        // What the method's frame would show, by source name; no compiler bookkeeping.
        var locals = (await InspectionTools.GetVariables(mgr, task.VariablesReference)).Items;
        Assert.Equal("this", locals[0].Name);
        Assert.Equal("\"SKU-1\"", locals.Single(v => v.Name == "sku").Value);
        Assert.Equal("12.5", locals.Single(v => v.Name == "unit").Value);
        Assert.Contains(locals, v => v.Name == "quantity" && v.Address is not null);
        Assert.DoesNotContain(locals, v => v.Name.StartsWith('<'));

        // `this`, with its address (identity without running code) and its fields as stored,
        // including the primary-constructor capture the debugger does not list.
        var self = locals[0];
        Assert.Equal("PriceCache", self.Type);
        Assert.StartsWith("0x", self.Address);
        var fields = (await InspectionTools.GetVariables(mgr, self.VariablesReference)).Items;
        Assert.Contains(fields, v => v.Name == "<known>P" && v.VariablesReference != 0);
        var misses = fields.Single(v => v.Name == "_misses");

        // Values formatted from memory, and a struct and an array that expand.
        string Value(string name) => fields.Single(v => v.Name == name).Value;
        Assert.Equal("00:05:00", Value("_ttl"));
        Assert.Equal("0f8fad5b-d9cb-469f-a165-70867728950e", Value("_id"));
        Assert.Equal("0", Value("_closed")); // an enum, as its number
        Assert.Equal("'E'", Value("_symbol"));
        Assert.Equal("true", Value("_enabled"));
        Assert.Equal("0.25", Value("_rate"));      // invariant culture, whatever the machine's
        Assert.Equal("-42", Value("_balance"));
        var last = (await InspectionTools.GetVariables(mgr, fields.Single(v => v.Name == "_last").VariablesReference)).Items;
        Assert.Equal(["9.99", "2026-12-14T08:30:00.0000000Z"], last.Select(v => v.Value));
        var tiers = fields.Single(v => v.Name == "_tiers");
        Assert.Equal("{System.Int32[3]}", tiers.Value);
        var page = await InspectionTools.GetVariables(mgr, tiers.VariablesReference, max: 2, offset: 1);
        Assert.Equal(["[1]", "[2]"], page.Items.Select(v => v.Name));
        Assert.Equal(["5", "10"], page.Items.Select(v => v.Value));
        Assert.Equal(3, page.Total);

        // The method holds the semaphore while it waits. Its fields are read, and no property is
        // listed, so nothing (such as AvailableWaitHandle) is created by reading them.
        var semaphore = (await InspectionTools.GetVariables(mgr, misses.VariablesReference)).Items;
        Assert.Equal("0", semaphore.Single(v => v.Name == "m_currentCount").Value);
        Assert.Equal("null", semaphore.Single(v => v.Name == "m_waitHandle").Value);
        Assert.DoesNotContain(semaphore, v => v.Name is "AvailableWaitHandle" or "CurrentCount");
        var again = (await InspectionTools.GetVariables(mgr, misses.VariablesReference)).Items;
        Assert.Equal("null", again.Single(v => v.Name == "m_waitHandle").Value);

        // A Task that is not a state machine expands into its own fields.
        var other = waiting.First(t => t.AsyncMethod is null);
        Assert.Contains((await InspectionTools.GetVariables(mgr, other.VariablesReference)).Items, v => v.Name == "m_stateFlags");
    }

    static async Task Cleanup(SessionManager mgr)
    {
        try { await LifecycleTools.DebugStop(mgr); } catch { }
        await mgr.DisposeAsync();
    }
}

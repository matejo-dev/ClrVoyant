using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Inspection;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// The runtime-sensitive part of the suite, run against a debuggee built for each of
/// .NET 8, 9 and 10 (the runtimes ClrVoyant claims to debug). The control loop goes
/// through netcoredbg, whose behaviour depends on the target runtime's debugging
/// services; the inspection test reads the target heap through ClrMD, whose type
/// layouts (Task, async state machines) change between runtime versions. A runtime that
/// is not installed shows up as a skipped row, not a pass.
/// </summary>
[Trait("Category", "Integration")]
public sealed class TargetRuntimeTests
{
    [TargetRuntimeTheory, AllTargetRuntimes]
    public async Task Breakpoint_stop_callstack_variables_loop(string tfm)
    {
        var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));
        try
        {
            await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDllFor(tfm));
            await BreakpointTools.SetBreakpoint(mgr, TestPaths.SampleAppSrc, TestPaths.BreakpointLine);

            var stop = await ExecutionTools.Continue(mgr, null, 30000);
            Assert.Equal(SessionState.Stopped, stop.State);
            Assert.Equal(TestPaths.BreakpointLine, stop.Stop!.Line);

            var frames = await InspectionTools.GetCallstack(mgr, null, 0, 20);
            Assert.Contains("Compute", frames[0].Function);
            Assert.Equal(TestPaths.BreakpointLine, frames[0].Line);

            var scopes = await InspectionTools.GetScopes(mgr, frames[0].Id);
            var locals = (await InspectionTools.GetVariables(mgr, scopes[0].VariablesReference)).Items;
            Assert.Contains(locals, v => v.Name == "n");
            Assert.Contains(locals, v => v.Name == "squared");

            var eval = await InspectionTools.Evaluate(mgr, "n * n", frames[0].Id, "repl");
            Assert.True(int.TryParse(eval.Result, out _));
        }
        finally { await Cleanup(mgr); }
    }

    [TargetRuntimeTheory, AllTargetRuntimes]
    public async Task ClrMd_task_and_async_graph_inspection(string tfm)
    {
        var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));
        using var inspector = new TaskInspector();
        try
        {
            await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDllFor(tfm));
            await BreakpointTools.SetBreakpoint(mgr, TestPaths.SampleAppSrc, TestPaths.BreakpointLine);
            var stop = await ExecutionTools.Continue(mgr, null, 30000);
            Assert.Equal(SessionState.Stopped, stop.State);

            // Task enumeration with status and the owning async method.
            var tasksPage = await TaskTools.ListTasks(mgr, inspector);
            var tasks = tasksPage.Items;
            Assert.NotEmpty(tasks);
            Assert.False(tasksPage.Truncated); // the sample has a handful of Tasks, far below the default window
            Assert.Equal(tasks.Count, tasksPage.Total);
            Assert.Contains(tasks, t => t.Status == "WaitingForActivation");
            Assert.Contains(tasks, t => t.AsyncMethod is "AwaitForever" or "Main");
            Assert.All(tasks, t => Assert.Equal(stop.Stop!.StopId, t.StopId)); // read at this stop, and saying so

            var waitingPage = await TaskTools.ListTasks(mgr, inspector, status: "waitingforactivation");
            var waiting = waitingPage.Items;
            Assert.NotEmpty(waiting);
            Assert.Equal(waiting.Count, waitingPage.Total); // the total counts the filtered set, not the whole heap
            Assert.All(waiting, t => Assert.Equal("WaitingForActivation", t.Status));

            // Lookup by address round-trips.
            var got = await TaskTools.GetTask(mgr, inspector, tasks[0].Address);
            Assert.NotNull(got);
            Assert.Equal(tasks[0].Address, got!.Address);

            // Async graph: an awaiting edge exists and the async call stack follows continuations.
            var graph = (await TaskTools.GetAsyncGraph(mgr, inspector)).Items;
            Assert.NotEmpty(graph);
            Assert.All(graph, n => Assert.Equal(stop.Stop!.StopId, n.StopId));
            Assert.Contains(graph, n => n.Awaiting.Count > 0);

            var withCont = graph.FirstOrDefault(n => n.ContinuationAddress is not null) ?? graph[0];
            var chain = await TaskTools.GetAsyncCallstack(mgr, inspector, withCont.Address);
            Assert.NotEmpty(chain);
        }
        finally { await Cleanup(mgr); }
    }

    /// <summary>
    /// The wait chains of the sample (one case per way a chain can end), as the async tools
    /// report them at the breakpoint. Each node is found by the compiler-generated name of its
    /// state machine, which is stable across runtimes.
    /// </summary>
    [TargetRuntimeTheory, AllTargetRuntimes]
    public async Task Wait_chains_of_the_sample_as_read_at_the_breakpoint(string tfm)
    {
        var mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));
        using var inspector = new TaskInspector();
        try
        {
            await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDllFor(tfm));
            await BreakpointTools.SetBreakpoint(mgr, TestPaths.SampleAppSrc, TestPaths.BreakpointLine);
            Assert.Equal(SessionState.Stopped, (await ExecutionTools.Continue(mgr, null, 30000)).State);

            var tasks = (await TaskTools.ListTasks(mgr, inspector)).Items;
            var graph = (await TaskTools.GetAsyncGraph(mgr, inspector)).Items;
            AsyncNode Node(string marker) => Assert.Single(graph, n => n.TypeName.Contains(marker, StringComparison.Ordinal));

            // Main is running (the thread is in Calc.Compute), yet looks like any other node with
            // nothing to await; its chain ends at once, with no reason given.
            var main = Node("<<Main>$>d__");
            Assert.Empty(main.Awaiting);
            Assert.Null(main.ContinuationAddress);
            Assert.Single(await TaskTools.GetAsyncCallstack(mgr, inspector, main.Address));

            // AwaitForever is parked on the TaskCompletionSource's Task. That Task has no async
            // method in the graph, but get_task names the method of its continuation.
            var forever = Assert.Single(graph, n => n.TypeName.Contains("g__AwaitForever|", StringComparison.Ordinal)
                && n.Awaiting.Count == 1 && graph.Any(g => g.Address == n.Awaiting[0]));
            var gate = Assert.Single(graph, n => n.Address == forever.Awaiting[0]);
            Assert.Null(gate.AsyncMethod);
            Assert.Equal("AwaitForever", (await TaskTools.GetTask(mgr, inspector, gate.Address))!.AsyncMethod);

            // A slow Task.Delay is awaited like any other Task.
            var slow = Node("g__SlowWait|");
            Assert.Contains(tasks, t => t.Address == Assert.Single(slow.Awaiting) && t.TypeName.Contains("DelayPromise", StringComparison.Ordinal));

            // Reading an empty channel awaits a ValueTask that holds no Task: an empty list.
            Assert.Empty(Node("g__ReadOne|").Awaiting);

            // Two Tasks awaiting each other: the chain stops when it comes back, with no reason given.
            var cycle = graph.Where(n => n.TypeName.Contains("g__AwaitOther|", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, cycle.Count);
            var loop = await TaskTools.GetAsyncCallstack(mgr, inspector, cycle[0].Address);
            Assert.Equal(2, loop.Count);
            Assert.Equal(loop[0].Address, loop[1].ContinuationAddress);

            // One Task awaited by two methods (its continuation is a list) is not in the graph,
            // though both nodes that await it point at it; its chain is the Task alone.
            var twoWaiters = graph.Where(n => n.TypeName.Contains("g__AwaitForever|", StringComparison.Ordinal) && n.Address != forever.Address).ToList();
            Assert.Equal(2, twoWaiters.Count);
            string shared = Assert.Single(twoWaiters.SelectMany(n => n.Awaiting).Distinct());
            Assert.DoesNotContain(graph, n => n.Address == shared);
            Assert.Null(Assert.Single(await TaskTools.GetAsyncCallstack(mgr, inspector, shared)).ContinuationAddress);

            // An async lambda in the top-level program is labelled Main; one in a named type's method
            // has no method name and, awaiting no Task and awaited by none, is not in the graph.
            Assert.Equal("Main", Node(">b__").AsyncMethod);
            var lambda = Assert.Single(tasks, t => t.TypeName.Contains("<<ReadInLambda>b__", StringComparison.Ordinal));
            Assert.Null(lambda.AsyncMethod);
            Assert.DoesNotContain(graph, n => n.Address == lambda.Address);

            // An address that is not a Task: an empty chain and no task.
            const string notATask = "0x10";
            Assert.Empty(await TaskTools.GetAsyncCallstack(mgr, inspector, notATask));
            Assert.Null(await TaskTools.GetTask(mgr, inspector, notATask));
        }
        finally { await Cleanup(mgr); }
    }

    static async Task Cleanup(SessionManager mgr)
    {
        foreach (var s in mgr.List())
        {
            try { await mgr.StopAsync(s.SessionId); } catch { }
        }
        await mgr.DisposeAsync();
    }
}

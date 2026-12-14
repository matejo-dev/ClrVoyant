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
            await LaunchAsync(mgr, tfm);
            await BreakpointTools.SetBreakpoint(mgr, TestPaths.SampleAppSrc, TestPaths.BreakpointLine);

            var stop = await ExecutionTools.Continue(mgr, null, 30000);
            StopAssert.Stopped(mgr, stop);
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
            await LaunchAsync(mgr, tfm);
            await BreakpointTools.SetBreakpoint(mgr, TestPaths.SampleAppSrc, TestPaths.BreakpointLine);
            var stop = await ExecutionTools.Continue(mgr, null, 30000);
            StopAssert.Stopped(mgr, stop);

            // Task enumeration with status and the owning async method.
            var tasksPage = await TaskTools.ListTasks(mgr, inspector);
            var tasks = tasksPage.Items;
            Assert.NotEmpty(tasks);
            Assert.False(tasksPage.Truncated); // the sample has a handful of Tasks, far below the default window
            Assert.Equal(tasks.Count, tasksPage.Total);
            Assert.Contains(tasks, t => t.Status == "WaitingForActivation");
            Assert.Contains(tasks, t => t.AsyncMethod is "AwaitForever" or "Main");
            Assert.All(tasks, t => Assert.Equal(stop.Stop!.StopId, t.StopId)); // read at this stop, and saying so
            // A completed Task has run its continuations: none is reported (the sample has a faulted one).
            var completed = tasks.Where(t => t.Status is "RanToCompletion" or "Faulted" or "Canceled").ToList();
            Assert.Contains(completed, t => t.Status == "Faulted");
            // An id is reported only where the runtime assigned one: the sample reads the faulted Task's.
            Assert.All(tasks, t => Assert.NotEqual(0, t.TaskId));
            Assert.Contains(completed, t => t.Status == "Faulted" && t.TaskId is not null);
            Assert.All(completed, t => Assert.Null(t.Continuation));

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
            await LaunchAsync(mgr, tfm);
            await BreakpointTools.SetBreakpoint(mgr, TestPaths.SampleAppSrc, TestPaths.BreakpointLine);
            StopAssert.Stopped(mgr, await ExecutionTools.Continue(mgr, null, 30000));

            var tasks = (await TaskTools.ListTasks(mgr, inspector)).Items;
            var graph = (await TaskTools.GetAsyncGraph(mgr, inspector)).Items;
            AsyncNode Node(string marker) => Assert.Single(graph, n => n.TypeName.Contains(marker, StringComparison.Ordinal));

            // Main is running (the thread is in Calc.Compute): read as not suspended, unlike a
            // method parked at an await. Its chain ends at a thread blocked on it, not at a Task.
            var main = Node("<<Main>$>d__");
            Assert.Empty(main.Awaiting);
            Assert.Equal(WaitReasons.NotSuspended, main.AwaitingEmptyReason);
            var mainChain = Assert.Single(await TaskTools.GetAsyncCallstack(mgr, inspector, main.Address));
            Assert.Equal(WaitReasons.NotATask, mainChain.ChainEnd);
            Assert.Equal("System.Threading.Tasks.Task+SetOnInvokeMres", mainChain.ContinuationType);

            // AwaitForever is suspended on the TaskCompletionSource's Task. asyncMethod is the Task's
            // own method in every tool, so that Task has none, in get_task as in the graph.
            var forever = Assert.Single(graph, n => n.TypeName.Contains("g__AwaitForever|", StringComparison.Ordinal)
                && n.Awaiting.Count == 1 && graph.Any(g => g.Address == n.Awaiting[0] && g.ContinuationAddress == n.Address));
            Assert.Null(forever.AwaitingEmptyReason);
            var gate = Assert.Single(graph, n => n.Address == forever.Awaiting[0]);
            Assert.Null(gate.AsyncMethod);
            Assert.Equal(WaitReasons.NotAStateMachine, gate.AwaitingEmptyReason);
            Assert.Null((await TaskTools.GetTask(mgr, inspector, gate.Address))!.AsyncMethod);
            Assert.All(tasks, t => Assert.Equal(TaskInspector.ExtractAsyncMethod(t.TypeName), t.AsyncMethod));
            Assert.All(tasks, t => Assert.Equal(TaskInspector.ExtractAsyncType(t.TypeName), t.AsyncType));
            Assert.All(graph, n => Assert.Equal(TaskInspector.ExtractAsyncType(n.TypeName), n.AsyncType));
            // The type is what tells two methods of the same name apart; a lambda gets the type it
            // is written in even though it has no method name.
            Assert.Equal("PriceCache", Assert.Single(graph, n => n.AsyncMethod == "PriceAsync").AsyncType);
            Assert.Equal("Program", forever.AsyncType);
            Assert.Null(gate.AsyncType);
            var readInLambda = Assert.Single(graph, n => n.TypeName.Contains("<ReadInLambda>b__", StringComparison.Ordinal));
            Assert.Null(readInLambda.AsyncMethod);
            Assert.Equal("Workers", readInLambda.AsyncType);

            // A slow Task.Delay and a Task that is never completed read the same way: they differ in
            // the observed type of the awaited Task only, and nothing calls one healthy or stuck.
            var slow = Node("g__SlowWait|");
            var delay = Assert.Single(graph, n => n.Address == Assert.Single(slow.Awaiting));
            Assert.Contains("DelayPromise", delay.TypeName, StringComparison.Ordinal);
            static AsyncNode Shape(AsyncNode n) => n with { Address = "", AsyncMethod = null, TypeName = "", Awaiting = Array.Empty<string>(), ContinuationAddress = n.ContinuationAddress is null ? null : "", VariablesReference = 0 };
            Assert.Equal(Shape(forever), Shape(slow));
            Assert.Equal(Shape(gate), Shape(delay));

            // Reading an empty channel awaits a ValueTask whose source is the channel's operation.
            var read = Node("g__ReadOne|");
            Assert.Empty(read.Awaiting);
            Assert.Equal(WaitReasons.AwaiterHoldsNoTask, read.AwaitingEmptyReason);
            Assert.StartsWith("System.Runtime.CompilerServices.ValueTaskAwaiter<", read.AwaiterType);
            Assert.StartsWith("System.Threading.Channels.", read.AwaitedObjectType);

            // A ValueTask backed by a Task is followed to that Task.
            var valueTask = Node("g__AwaitValueTask|");
            Assert.Equal(valueTask.Address, Assert.Single(graph, n => n.Address == Assert.Single(valueTask.Awaiting)).ContinuationAddress);

            // Two Tasks awaiting each other: the chain stops where it comes back, and says so; it
            // does not say why they wait.
            var cycle = graph.Where(n => n.TypeName.Contains("g__AwaitOther|", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, cycle.Count);
            var loop = await TaskTools.GetAsyncCallstack(mgr, inspector, cycle[0].Address);
            Assert.Equal(2, loop.Count);
            Assert.Equal(loop[0].Address, loop[1].ContinuationAddress);
            Assert.Null(loop[0].ChainEnd);
            Assert.Equal(WaitReasons.AlreadyVisited, loop[1].ChainEnd);
            Assert.DoesNotContain("deadlock", System.Text.Json.JsonSerializer.Serialize(loop), StringComparison.OrdinalIgnoreCase);

            // One Task awaited by two methods is in the graph, with several continuations.
            var twoWaiters = graph.Where(n => n.TypeName.Contains("g__AwaitForever|", StringComparison.Ordinal) && n.Address != forever.Address).ToList();
            Assert.Equal(2, twoWaiters.Count);
            var shared = Assert.Single(graph, n => n.Address == Assert.Single(twoWaiters.SelectMany(w => w.Awaiting).Distinct()));
            Assert.Equal(WaitReasons.Several, shared.NoContinuationReason);
            Assert.Equal(WaitReasons.Several, Assert.Single(await TaskTools.GetAsyncCallstack(mgr, inspector, shared.Address)).ChainEnd);

            // Async lambdas have no method name of their own, and every one is in the graph.
            var lambdas = graph.Where(n => n.TypeName.Contains(">b__", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, lambdas.Count);
            Assert.All(lambdas, n => Assert.Null(n.AsyncMethod));
            Assert.Equal(WaitReasons.AwaiterHoldsNoTask, Node("<<ReadInLambda>b__").AwaitingEmptyReason);

            // Every state machine is in the graph, and every empty list or absent link says why.
            Assert.Equal(tasks.Count(t => t.TypeName.Contains("AsyncStateMachineBox", StringComparison.Ordinal)),
                graph.Count(n => n.TypeName.Contains("AsyncStateMachineBox", StringComparison.Ordinal)));
            Assert.All(graph, n => Assert.True(n.Awaiting.Count > 0 || n.AwaitingEmptyReason is not null, n.Address));
            Assert.All(graph, n => Assert.True(n.ContinuationAddress is not null || n.NoContinuationReason is not null, n.Address));

            // An address that is not a Task: an empty chain and no task.
            const string notATask = "0x10";
            Assert.Empty(await TaskTools.GetAsyncCallstack(mgr, inspector, notATask));
            Assert.Null(await TaskTools.GetTask(mgr, inspector, notATask));
        }
        finally { await Cleanup(mgr); }
    }

    /// <summary>Launch the sample built for <paramref name="tfm"/>, once more if netcoredbg abandoned the
    /// first launch after its fixed 5 s startup wait. These tests are often the first to start the
    /// net8.0 and net9.0 runtimes on a CI runner, and that cold start has gone over 5 s on busy runners
    /// (a rerun passed). What they test begins after the launch; the error itself is covered in
    /// LaunchErrorTests. Any other failure, or a second timeout, fails the test.</summary>
    static async Task LaunchAsync(SessionManager mgr, string tfm)
    {
        try { await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDllFor(tfm)); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith(DapEngine.StartupTimeoutMessage, StringComparison.Ordinal))
        {
            await LifecycleTools.DebugLaunch(mgr, TestPaths.SampleAppDllFor(tfm));
        }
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

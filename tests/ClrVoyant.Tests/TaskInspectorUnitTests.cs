using ClrVoyant.Core;
using ClrVoyant.Inspection;

namespace ClrVoyant.Tests;

public class TaskInspectorUnitTests
{
    [Theory]
    [InlineData(0x200000, "Faulted")]
    [InlineData(0x400000, "Canceled")]
    [InlineData(0x1000000, "RanToCompletion")]
    [InlineData(0x800000, "WaitingForChildrenToComplete")]
    [InlineData(0x20000, "Running")]
    [InlineData(0x10000, "WaitingToRun")]
    [InlineData(0x2000000, "WaitingForActivation")]
    [InlineData(0, "Created")]
    public void StatusOf_decodes_state_flags(int flags, string expected)
        => Assert.Equal(expected, TaskInspector.StatusOf(flags));

    [Fact]
    public void StatusOf_faulted_takes_priority_over_started()
        => Assert.Equal("Faulted", TaskInspector.StatusOf(0x200000 | 0x10000));

    [Theory]
    // ordinary async method
    [InlineData("...+AsyncStateMachineBox<Zoo+<DoWork>d__2>", "DoWork")]
    // top-level local function
    [InlineData("...+AsyncStateMachineBox<Program+<<<Main>$>g__AwaitForever|0_1>d>", "AwaitForever")]
    // top-level statements (Main)
    [InlineData("...+AsyncStateMachineBox<Program+<<Main>$>d__0>", "Main")]
    public void ExtractAsyncMethod_recovers_method_name(string typeName, string expected)
        => Assert.Equal(expected, TaskInspector.ExtractAsyncMethod(typeName));

    [Fact]
    public void ExtractAsyncMethod_returns_null_for_non_state_machine()
    {
        Assert.Null(TaskInspector.ExtractAsyncMethod("System.Threading.Tasks.Task<System.Int32>"));
        Assert.Null(TaskInspector.ExtractAsyncMethod(null));
    }

    [Theory]
    // a lambda in top-level code: its name contains <Main>$, but the lambda is not Main
    [InlineData("...+AsyncStateMachineBox<Program+<>c+<<<Main>$>b__0_2>d>")]
    // a lambda in a method of a named type
    [InlineData("...+AsyncStateMachineBox<Workers+<>c__DisplayClass0_0+<<ReadInLambda>b__0>d>")]
    // a lambda inside a local function: the local function is not the method that waits
    [InlineData("...+AsyncStateMachineBox<Program+<>c+<<<Main>g__Local|0_0>b__1>d>")]
    public void ExtractAsyncMethod_names_no_method_for_an_async_lambda(string typeName)
        => Assert.Null(TaskInspector.ExtractAsyncMethod(typeName));

    [Fact]
    public void ExtractAsyncMethod_names_a_local_function_declared_inside_a_lambda()
        => Assert.Equal("Local", TaskInspector.ExtractAsyncMethod("...+AsyncStateMachineBox<Program+<>c+<<<Main>b__0_0>g__Local|0_1>d>"));

    const string Builder = "System.Runtime.CompilerServices.AsyncTaskMethodBuilder<System.Int32>+";

    [Theory]
    // names as read from the sample's heap
    [InlineData(Builder + "AsyncStateMachineBox<PriceCache+<PriceAsync>d__12>", "PriceCache")]
    [InlineData(Builder + "AsyncStateMachineBox<Program+<<<Main>$>g__AwaitForever|0_4>d>", "Program")]
    [InlineData(Builder + "AsyncStateMachineBox<Program+<<Main>$>d__0>", "Program")]
    // a namespace, and a type nested in another, are kept whole
    [InlineData(Builder + "AsyncStateMachineBox<Fulfillment.Pricing.CachedPriceSource+<GetPriceAsync>d__3>", "Fulfillment.Pricing.CachedPriceSource")]
    [InlineData(Builder + "AsyncStateMachineBox<Shop.Outer+Inner+<RunAsync>d__1>", "Shop.Outer+Inner")]
    // a '+' inside a generic argument does not separate nested types
    [InlineData(Builder + "AsyncStateMachineBox<Shop.Repo<Shop.Outer+Item>+<LoadAsync>d__2>", "Shop.Repo<Shop.Outer+Item>")]
    // a box subclass keeps the same type argument
    [InlineData("System.Runtime.CompilerServices.AsyncTaskMethodBuilder<System.Int32>+DebugFinalizableAsyncStateMachineBox<Zoo+<DoWork>d__2>", "Zoo")]
    public void ExtractAsyncType_recovers_the_type_the_method_is_written_in(string typeName, string expected)
        => Assert.Equal(expected, TaskInspector.ExtractAsyncType(typeName));

    [Theory]
    // a lambda's state machine sits in a type the compiler generates (<>c, a display class):
    // the type reported is the one the lambda is written in
    [InlineData("...+AsyncStateMachineBox<Program+<>c+<<<Main>$>b__0_2>d>", "Program")]
    [InlineData("...+AsyncStateMachineBox<Workers+<>c__DisplayClass0_0+<<ReadInLambda>b__0>d>", "Workers")]
    [InlineData("...+AsyncStateMachineBox<Program+<>c+<<<Main>b__0_0>g__Local|0_1>d>", "Program")]
    [InlineData("...+AsyncStateMachineBox<Shop.Jobs+<>c__DisplayClass1_0+<>c__DisplayClass1_1+<<Run>b__1>d>", "Shop.Jobs")]
    public void ExtractAsyncType_names_the_type_an_async_lambda_is_written_in(string typeName, string expected)
        => Assert.Equal(expected, TaskInspector.ExtractAsyncType(typeName));

    [Theory]
    [InlineData(null)]
    [InlineData("System.Threading.Tasks.Task<System.Int32>")]
    [InlineData("System.Threading.Tasks.Task+DelayPromise")]
    public void ExtractAsyncType_returns_null_for_a_Task_that_is_not_a_state_machine(string? typeName)
        => Assert.Null(TaskInspector.ExtractAsyncType(typeName));

    [Theory]
    // not a state machine: nothing of its own to await, whatever else was read
    [InlineData(false, null, 0, false, WaitReasons.NotAStateMachine)]
    [InlineData(false, 0, 1, true, WaitReasons.NotAStateMachine)]
    // the state could not be read: nothing is claimed
    [InlineData(true, null, 0, false, WaitReasons.Unknown)]
    // running or not started (-1), finished (-2)
    [InlineData(true, -1, 0, false, WaitReasons.NotSuspended)]
    [InlineData(true, -2, 0, false, WaitReasons.NotSuspended)]
    // suspended on a Task: the list is not empty, no reason
    [InlineData(true, 0, 1, false, null)]
    [InlineData(true, 3, 1, true, null)]
    // suspended on an awaiter that holds something else
    [InlineData(true, 0, 0, true, WaitReasons.AwaiterHoldsNoTask)]
    // suspended, but no awaiter could be read: not "suspended on nothing"
    [InlineData(true, 1, 0, false, WaitReasons.Unknown)]
    public void ClassifyAwaiting_claims_only_what_was_read(bool isStateMachine, int? state, int tasksFound, bool nonTaskAwaiterFound, string? expected)
        => Assert.Equal(expected, TaskInspector.ClassifyAwaiting(isStateMachine, state, tasksFound, nonTaskAwaiterFound));

    [Theory]
    // a completed Task's continuations have run, whatever the field holds now
    [InlineData("RanToCompletion", true, false, false, "System.Object", WaitReasons.Completed)]
    [InlineData("Faulted", false, false, false, null, WaitReasons.Completed)]
    [InlineData("Canceled", true, true, false, null, WaitReasons.Completed)]
    // the field or the object's type could not be read
    [InlineData("WaitingForActivation", false, false, false, null, WaitReasons.Unknown)]
    [InlineData("WaitingForActivation", true, true, false, null, WaitReasons.None)]
    [InlineData("WaitingForActivation", true, false, true, "Foo+AsyncStateMachineBox<Bar>", null)]
    [InlineData("WaitingForActivation", true, false, false, "System.Collections.Generic.List<System.Object>", WaitReasons.Several)]
    [InlineData("WaitingForActivation", true, false, false, "System.Threading.Tasks.Task+SetOnInvokeMres", WaitReasons.NotATask)]
    [InlineData("WaitingForActivation", true, false, false, "System.Action", WaitReasons.NotATask)]
    public void ClassifyContinuation_claims_only_what_was_read(string status, bool read, bool isNull, bool isTask, string? typeName, string? expected)
        => Assert.Equal(expected, TaskInspector.ClassifyContinuation(status, read, isNull, isTask, typeName));

    // On completion the runtime swaps the continuation for a sentinel object: not a continuation.
    [Theory]
    [InlineData("RanToCompletion", null)]
    [InlineData("Faulted", null)]
    [InlineData("Canceled", null)]
    [InlineData("WaitingForActivation", "System.Object")]
    [InlineData("Running", "System.Object")]
    public void A_completed_task_reports_no_continuation(string status, string? reported)
        => Assert.Equal(reported, TaskInspector.ReportedContinuation(status, "System.Object"));

    [Theory]
    [InlineData(0, null)]  // never read: the runtime has not assigned one
    [InlineData(1, 1L)]
    [InlineData(4711, 4711L)]
    public void A_task_id_is_reported_only_once_assigned(int raw, long? reported)
        => Assert.Equal(reported, TaskInspector.AssignedId(raw));
}

using ClrVoyant.Core;
using ClrVoyant.Tests.Fakes;

namespace ClrVoyant.Tests;

public class SessionTests
{
    static Session NewSession(FakeDebugEngine engine, string id = "s1") => new(id, engine);

    [Fact]
    public async Task Continue_returns_stopped_with_enriched_location()
    {
        var fake = new FakeDebugEngine { StopOnResume = new("raw.cs", 10, "breakpoint", 1) };
        var s = NewSession(fake);

        var outcome = await s.ContinueAsync(null, TimeSpan.FromSeconds(2));

        Assert.Equal(SessionState.Stopped, outcome.State);
        Assert.Equal(1, fake.ContinueCalls);
        // EnrichAsync rewrites file/line from the top stack frame.
        Assert.Equal("Enriched.cs", outcome.Stop!.File);
        Assert.Equal(42, outcome.Stop!.Line);
        Assert.Equal("breakpoint", outcome.Stop!.Reason);
        // The stop is named, and enrichment keeps the name.
        Assert.True(s.StopId > 0);
        Assert.Equal(s.StopId, outcome.Stop!.StopId);
    }

    [Fact]
    public async Task Continue_times_out_and_leaves_target_running()
    {
        var fake = new FakeDebugEngine { StopOnResume = null }; // never stops
        var s = NewSession(fake);

        var outcome = await s.ContinueAsync(null, TimeSpan.FromMilliseconds(150));

        Assert.Equal(SessionState.Running, outcome.State);
        Assert.Null(outcome.Stop);
    }

    [Fact]
    public async Task Continue_reports_exit_when_process_exits()
    {
        var fake = new FakeDebugEngine { ExitOnResume = true };
        var s = NewSession(fake);

        var outcome = await s.ContinueAsync(null, TimeSpan.FromSeconds(2));

        Assert.Equal(SessionState.Exited, outcome.State);
        Assert.Null(outcome.Stop);
    }

    [Theory]
    [InlineData(StepKind.Over)]
    [InlineData(StepKind.Into)]
    [InlineData(StepKind.Out)]
    public async Task Step_records_kind_and_returns_stop(StepKind kind)
    {
        var fake = new FakeDebugEngine { StopOnResume = new("s.cs", 5, "step", 1) };
        var s = NewSession(fake);

        var outcome = await s.StepAsync(kind, threadId: 1, TimeSpan.FromSeconds(2));

        Assert.Equal(SessionState.Stopped, outcome.State);
        Assert.Equal(kind, Assert.Single(fake.Steps));
    }

    [Fact]
    public async Task Breakpoint_store_assigns_stable_ids_and_resends_full_set()
    {
        var fake = new FakeDebugEngine();
        var s = NewSession(fake);

        var bp1 = await s.AddBreakpointAsync("a.cs", new BreakpointRequest(10));
        var bp2 = await s.AddBreakpointAsync("a.cs", new BreakpointRequest(20));

        Assert.Equal(1, bp1.Id);
        Assert.Equal(2, bp2.Id);
        Assert.True(bp1.Verified);
        Assert.Equal(10, bp1.Line);
        Assert.Equal(20, bp2.Line);

        // Each add re-sends the FULL desired set for the file (DAP replace semantics).
        Assert.Equal(2, fake.SetBreakpointCalls.Count);
        Assert.Single(fake.SetBreakpointCalls[0].bps);
        Assert.Equal(2, fake.SetBreakpointCalls[1].bps.Count);

        var listed = await s.ListBreakpointsAsync();
        Assert.Equal(2, listed.Count);

        // Removing the first re-sends only the remaining breakpoint.
        Assert.True(await s.RemoveBreakpointAsync(bp1.Id));
        Assert.Equal(3, fake.SetBreakpointCalls.Count);
        Assert.Equal(20, Assert.Single(fake.SetBreakpointCalls[2].bps).Line);

        var afterRemove = await s.ListBreakpointsAsync();
        Assert.Equal(2, Assert.Single(afterRemove).Id);
    }

    [Fact]
    public async Task RemoveBreakpoint_returns_false_for_unknown_id()
    {
        var s = NewSession(new FakeDebugEngine());
        Assert.False(await s.RemoveBreakpointAsync(999));
    }

    [Fact]
    public async Task ClearBreakpoints_removes_all_across_files_and_resends_empty()
    {
        var fake = new FakeDebugEngine();
        var s = NewSession(fake);
        await s.AddBreakpointAsync("a.cs", new BreakpointRequest(10));
        await s.AddBreakpointAsync("a.cs", new BreakpointRequest(20));
        await s.AddBreakpointAsync("b.cs", new BreakpointRequest(5));

        int cleared = await s.ClearBreakpointsAsync();

        Assert.Equal(3, cleared);
        Assert.Empty(await s.ListBreakpointsAsync());
        // The last call per file must be an empty set (engine clears the file).
        Assert.Empty(fake.SetBreakpointCalls[^1].bps);
        Assert.Equal(0, (await s.ClearBreakpointsAsync())); // idempotent: nothing left
    }

    [Fact]
    public async Task Introspection_throws_when_not_stopped()
    {
        var fake = new FakeDebugEngine { State = SessionState.Running };
        var s = NewSession(fake);
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.GetThreadsAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.GetStackTraceAsync(1, 0, 1));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.GetScopesAsync(0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.GetVariablesAsync(1, 0, 10));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.EvaluateAsync("x", null, null));
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.GetExceptionInfoAsync(1));
    }

    [Fact]
    public void Spontaneous_stop_raises_event_and_records_last_stop()
    {
        var fake = new FakeDebugEngine();
        var s = NewSession(fake);
        SessionStop? captured = null;
        s.SpontaneousStop += (sess, stop, _) => captured = stop;

        fake.RaiseStopped(new("x.cs", 7, "breakpoint", 3));

        Assert.NotNull(captured);
        Assert.Equal("s1", captured!.SessionId);
        Assert.Equal(7, s.LastStop!.Line);
        Assert.True(s.StopId > 0);
        Assert.Equal(s.StopId, captured.Stop!.StopId);
        Assert.Equal(s.StopId, s.LastStop.StopId);
    }

    [Fact]
    public async Task Two_spellings_of_one_path_share_one_breakpoint_set_where_the_file_system_ignores_case()
    {
        var fake = new FakeDebugEngine();
        var s = NewSession(fake);
        string upper = Path.Combine(Path.GetTempPath(), "FOO.cs");
        string lower = Path.Combine(Path.GetTempPath(), "foo.cs");

        await s.AddBreakpointAsync(upper, new BreakpointRequest(1));
        await s.AddBreakpointAsync(lower, new BreakpointRequest(2));

        var (file, bps) = fake.SetBreakpointCalls[^1];
        if (OperatingSystem.IsWindows())
        {
            // One file: the engine (replace-all per source) must get both lines, always
            // under the first spelling, or the two sets would coexist there.
            Assert.Equal(new[] { 1, 2 }, bps.Select(b => b.Line));
            Assert.All(fake.SetBreakpointCalls, c => Assert.Equal(upper, c.file));
        }
        else
        {
            // Case-sensitive file system: two different files.
            Assert.Equal(lower, file);
            Assert.Equal(2, Assert.Single(bps).Line);
        }
    }

    [Fact]
    public async Task A_breakpoint_the_engine_has_not_bound_is_reported_unverified_with_its_stable_id()
    {
        var fake = new FakeDebugEngine();
        fake.UnverifiedLines.Add(20);
        var s = NewSession(fake);

        var bound = await s.AddBreakpointAsync("a.cs", new BreakpointRequest(10));
        var pending = await s.AddBreakpointAsync("a.cs", new BreakpointRequest(20));

        Assert.True(bound.Verified);
        Assert.False(pending.Verified);
        Assert.Equal(new[] { (1, true), (2, false) }, (await s.ListBreakpointsAsync()).Select(b => (b.Id, b.Verified)));
    }

    [Fact]
    public async Task Function_breakpoints_share_the_id_space_can_be_removed_and_survive_a_restart()
    {
        var fake = new FakeDebugEngine();
        var s = NewSession(fake);
        var fileBp = await s.AddBreakpointAsync("a.cs", new BreakpointRequest(10));
        var fnBp = await s.AddFunctionBreakpointAsync(new FunctionBreakpointRequest("Ns.Type.Method"));
        Assert.NotEqual(fileBp.Id, fnBp.Id); // one id space across both kinds

        var replacement = new FakeDebugEngine();
        await s.RestartAsync(new LaunchRequest("a.dll"), replacement);
        // The new engine got both sets again, under the same stable ids.
        Assert.Equal("Ns.Type.Method", Assert.Single(Assert.Single(replacement.SetFunctionBreakpointCalls)).FunctionName);
        Assert.Equal(fnBp.Id, Assert.Single(await s.ListFunctionBreakpointsAsync()).Id);

        Assert.True(await s.RemoveBreakpointAsync(fnBp.Id));
        Assert.Empty(await s.ListFunctionBreakpointsAsync());
        Assert.Empty(replacement.SetFunctionBreakpointCalls[^1]); // the engine's set was emptied too
        Assert.Single(await s.ListBreakpointsAsync()); // the file breakpoint is untouched
    }

    [Fact]
    public async Task A_stop_is_still_reported_when_its_location_cannot_be_read()
    {
        var fake = new FakeDebugEngine { StopOnResume = new("raw.cs", 10, "breakpoint", 1), StackTraceFailure = new IOException("adapter busy") };
        var s = NewSession(fake);

        var outcome = await s.ContinueAsync(null, TimeSpan.FromSeconds(30));

        Assert.Equal(SessionState.Stopped, outcome.State);
        Assert.Equal("raw.cs", outcome.Stop!.File); // unenriched, but not lost
    }

    // ---- source breakpoints by content ----

    static async Task<string> WithSource(params string[] lines)
    {
        string path = Path.Combine(Path.GetTempPath(), $"clrvoyant-{Guid.NewGuid():N}.cs");
        await File.WriteAllLinesAsync(path, lines);
        return path;
    }

    [Fact]
    public async Task A_breakpoint_by_content_is_set_on_the_line_the_text_is_found_on()
    {
        string path = await WithSource("a();", "b();", "c();");
        try
        {
            var fake = new FakeDebugEngine();
            var bp = await NewSession(fake).AddSourceBreakpointAsync(path, new BreakpointRequest(0, Condition: "i > 1"), "b();");

            Assert.Equal(2, bp.Line);
            Assert.Equal(2, Assert.Single(Assert.Single(fake.SetBreakpointCalls).bps).Line);
            Assert.Equal("i > 1", fake.SetBreakpointCalls[0].bps[0].Condition); // the other fields travel along
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task The_line_is_only_a_hint_when_content_is_given()
    {
        string path = await WithSource("x++;", "y++;", "x++;");
        try
        {
            var bp = await NewSession(new FakeDebugEngine()).AddSourceBreakpointAsync(path, new BreakpointRequest(3), "x++;");

            Assert.Equal(3, bp.Line); // two matches, the hint picked the nearer
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Without_content_the_line_is_used_as_given_and_must_be_valid()
    {
        var fake = new FakeDebugEngine();
        var s = NewSession(fake);

        Assert.Equal(17, (await s.AddSourceBreakpointAsync("never-read.cs", new BreakpointRequest(17), content: null)).Line);
        foreach (int invalid in new[] { 0, -1 })
        {
            var ex = await Assert.ThrowsAsync<ArgumentException>(
                () => s.AddSourceBreakpointAsync("never-read.cs", new BreakpointRequest(invalid), content: null));
            Assert.Equal("Provide either a 1-based 'line' or the 'content' of the line to match.", ex.Message);
        }
        Assert.Single(fake.SetBreakpointCalls); // the invalid ones never reached the engine
    }

    // ---- the thread an operation applies to ----

    [Fact]
    public async Task The_thread_defaults_to_the_one_of_the_last_stop_and_an_explicit_one_wins()
    {
        var fake = new FakeDebugEngine { StopOnResume = new("raw.cs", 10, "breakpoint", 7) };
        var s = NewSession(fake);
        await s.ContinueAsync(null, TimeSpan.FromSeconds(2));

        await s.StepAsync(StepKind.Over, null, TimeSpan.FromSeconds(2));
        await s.GetStackTraceAsync(null, 0, 5);
        await s.GetStackTraceAsync(99, 0, 5);

        Assert.Equal([7], fake.StepThreadIds);
        // (the first stack trace request is the stop's own enrichment, of thread 7 too)
        Assert.Equal([7, 7, 7, 99], fake.StackTraceThreadIds);
    }

    [Fact]
    public async Task Without_a_stop_there_is_no_thread_to_default_to()
    {
        var fake = new FakeDebugEngine { State = SessionState.Running, StopOnResume = null };
        var s = NewSession(fake);

        var ex = Assert.Throws<InvalidOperationException>(() => s.ResolveThread(null));
        Assert.Equal("Session 's1' has no current thread (it has not stopped yet); pass threadId.", ex.Message);
        Assert.Equal(5, s.ResolveThread(5));
        // Stepping resolves the thread before it arms a wait: nothing was sent, nothing is left armed.
        await Assert.ThrowsAsync<InvalidOperationException>(() => s.StepAsync(StepKind.Over, null, TimeSpan.FromSeconds(1)));
        Assert.Empty(fake.Steps);
        Assert.Equal(SessionState.Running, (await s.ContinueAsync(null, TimeSpan.FromMilliseconds(50))).State);
    }

    // ---- variables are paged at the debugger, not sliced here ----

    [Fact]
    public async Task Variables_are_requested_as_a_window_with_one_lookahead_item()
    {
        var fake = new FakeDebugEngine();
        for (int i = 0; i < 12; i++) fake.Variables.Add(new Variable($"v{i}", "0", "int", 0)); // 13 in all with the default one
        var s = NewSession(fake);
        int locals = await LocalsAtAStopAsync(s, fake);

        var page = await s.GetVariablesAsync(locals, offset: 4, max: 5);

        Assert.Equal([(4, 6)], fake.VariablesRequests); // start=offset, count=max+1: never "everything"
        Assert.Equal(["v3", "v4", "v5", "v6", "v7"], page.Items.Select(v => v.Name));
        Assert.True(page.Truncated);
        Assert.Equal(9, page.NextOffset);
        Assert.Null(page.Total);

        var last = await s.GetVariablesAsync(locals, offset: 9, max: 5);
        Assert.Equal(["v8", "v9", "v10", "v11"], last.Items.Select(v => v.Name));
        Assert.False(last.Truncated);
    }

    // ---- every stop is named, and what a stop hands out is valid at that stop only ----

    // Stops the session and returns the reference of its Locals, obtained the way a caller does.
    static async Task<int> LocalsAtAStopAsync(Session s, FakeDebugEngine fake)
    {
        fake.RaiseStopped(new("F.cs", 1, "breakpoint", 1));
        int frame = (await s.GetStackTraceAsync(null, 0, 1))[0].Id;
        return (await s.GetScopesAsync(frame))[0].VariablesReference;
    }

    [Fact]
    public async Task Every_stop_gets_a_new_id_and_two_sessions_never_share_one()
    {
        var fake1 = new FakeDebugEngine();
        var fake2 = new FakeDebugEngine();
        var s1 = NewSession(fake1, "s1");
        var s2 = NewSession(fake2, "s2");

        fake1.RaiseStopped(new("a.cs", 1, "breakpoint", 1));
        long first = s1.StopId;
        fake2.RaiseStopped(new("a.cs", 1, "breakpoint", 1));
        var again = await s1.ContinueAsync(null, TimeSpan.FromSeconds(2));

        Assert.NotEqual(first, again.Stop!.StopId);
        Assert.Equal(s1.StopId, again.Stop.StopId);
        // Each session counted one or two stops, but their numbers do not collide.
        Assert.DoesNotContain(s2.StopId, new[] { first, s1.StopId });
    }

    [Fact]
    public async Task The_stop_is_shown_only_while_the_session_is_stopped()
    {
        var fake = new FakeDebugEngine { State = SessionState.Running, StopOnResume = null };
        var s = NewSession(fake);
        Assert.Null(s.ToInfo().Stop); // never stopped: no stop, so no stop id either

        fake.RaiseStopped(new("a.cs", 1, "breakpoint", 1));
        Assert.Equal(s.StopId, s.ToInfo().Stop!.StopId);

        Assert.Equal(SessionState.Running, (await s.ContinueAsync(null, TimeSpan.FromMilliseconds(50))).State);
        Assert.Null(s.ToInfo().Stop); // resumed: the earlier stop must not look current

        fake.RaiseExited(0);
        Assert.Null(s.ToInfo().Stop);
    }

    [Fact]
    public async Task A_restart_invalidates_the_stop_and_everything_it_handed_out()
    {
        var fake = new FakeDebugEngine();
        var s = NewSession(fake);
        int locals = await LocalsAtAStopAsync(s, fake);
        long before = s.StopId;

        var replacement = new FakeDebugEngine();
        await s.RestartAsync(new LaunchRequest("a.dll"), replacement);

        Assert.NotEqual(before, s.StopId);
        Assert.Null(s.ToInfo().Stop);
        replacement.RaiseStopped(new("a.cs", 1, "breakpoint", 1));
        Assert.NotEqual(before, s.StopId);
        // The new run's debugger hands out the same numbers again; the old reference is not one of them.
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => s.GetVariablesAsync(locals, 0, 10));
        Assert.Contains($"variablesReference {locals} was not returned at the current stop of session 's1'", ex.Message);
        Assert.Empty(replacement.VariablesReferences);
    }

    // netcoredbg restarts variablesReference at 1 on every stop: once the new stop has issued the
    // same number, an old reference would silently read the new stop's variables.
    [Fact]
    public async Task A_variables_reference_from_an_earlier_stop_is_refused_although_the_debugger_reuses_its_number()
    {
        var fake = new FakeDebugEngine();
        var s = NewSession(fake);
        int earlier = await LocalsAtAStopAsync(s, fake);
        int current = await LocalsAtAStopAsync(s, fake); // the debugger answered 100 both times

        Assert.NotEqual(earlier, current);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => s.GetVariablesAsync(earlier, 0, 10));
        Assert.Equal(
            $"variablesReference {earlier} was not returned at the current stop of session 's1' (stop {s.StopId}): references are valid only at the stop that returned them; call get_scopes again (or get_variables on the parent).",
            ex.Message);

        Assert.Single((await s.GetVariablesAsync(current, 0, 10)).Items);
        Assert.Equal([100], fake.VariablesReferences); // the debugger got its own number, once, for the current reference
    }

    [Fact]
    public async Task A_frame_id_from_an_earlier_stop_is_refused_by_scopes_and_evaluate()
    {
        var fake = new FakeDebugEngine();
        var s = NewSession(fake);
        fake.RaiseStopped(new("a.cs", 1, "breakpoint", 1));
        int earlier = (await s.GetStackTraceAsync(null, 0, 1))[0].Id;
        fake.RaiseStopped(new("a.cs", 1, "breakpoint", 1));
        int current = (await s.GetStackTraceAsync(null, 0, 1))[0].Id; // the debugger answered frame 0 both times

        Assert.NotEqual(earlier, current);
        var scopes = await Assert.ThrowsAsync<ArgumentException>(() => s.GetScopesAsync(earlier));
        Assert.Contains("frame ids are valid only at the stop that returned them; call get_callstack again", scopes.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => s.EvaluateAsync("x", earlier, null));

        await s.GetScopesAsync(current);
        await s.EvaluateAsync("x", current, null);
        await s.EvaluateAsync("x", null, null); // no frame: the debugger's top frame
        Assert.Equal([0], fake.ScopesFrameIds);
        Assert.Equal([0, null], fake.EvaluateFrameIds);
    }

    [Fact]
    public async Task A_reference_from_another_session_is_refused()
    {
        var fake1 = new FakeDebugEngine();
        var fake2 = new FakeDebugEngine();
        var s1 = NewSession(fake1, "s1");
        var s2 = NewSession(fake2, "s2");
        int fromS1 = await LocalsAtAStopAsync(s1, fake1);
        await LocalsAtAStopAsync(s2, fake2); // s2's debugger issued the very same number, 100

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => s2.GetVariablesAsync(fromS1, 0, 10));
        Assert.Contains("session 's2'", ex.Message);
    }

    [Fact]
    public async Task Within_a_stop_a_reference_keeps_its_number_and_zero_still_means_no_children()
    {
        var fake = new FakeDebugEngine();
        fake.Variables.Add(new Variable("child", "{...}", "Obj", 100));
        var s = NewSession(fake);
        int locals = await LocalsAtAStopAsync(s, fake);
        int frame = (await s.GetStackTraceAsync(null, 0, 1))[0].Id;

        Assert.Equal(locals, (await s.GetScopesAsync(frame))[0].VariablesReference);
        var vars = (await s.GetVariablesAsync(locals, 0, 10)).Items;
        Assert.Equal(0, vars[0].VariablesReference);          // a leaf stays a leaf
        Assert.Equal(locals, vars[1].VariablesReference);     // the same debugger reference, the same number

        fake.EvaluateReference = 0;
        Assert.Equal(0, (await s.EvaluateAsync("1", null, null)).VariablesReference);
        fake.EvaluateReference = 7;
        int expandable = (await s.EvaluateAsync("obj", null, null)).VariablesReference;
        await s.GetVariablesAsync(expandable, 0, 10);
        Assert.Equal(7, fake.VariablesReferences[^1]);
    }

    // 0 is the debugger's "nothing to expand", not a stale number: telling the caller to ask
    // get_scopes again would only get it 0 again.
    [Fact]
    public async Task Expanding_reference_0_says_there_is_nothing_behind_it_without_asking_the_debugger()
    {
        var fake = new FakeDebugEngine();
        var s = NewSession(fake);
        await LocalsAtAStopAsync(s, fake);

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => s.GetVariablesAsync(0, 0, 10));
        Assert.Equal(
            "variablesReference 0 means the debugger reports nothing to expand there (no children for that scope or value); there is nothing to read with it.",
            ex.Message);
        Assert.Empty(fake.VariablesReferences);
    }

    [Fact]
    public async Task A_bad_variables_window_is_refused_before_the_debugger_is_asked()
    {
        var fake = new FakeDebugEngine { State = SessionState.Stopped };
        var s = NewSession(fake);

        await Assert.ThrowsAsync<ArgumentException>(() => s.GetVariablesAsync(1, offset: 0, max: 0));
        await Assert.ThrowsAsync<ArgumentException>(() => s.GetVariablesAsync(1, offset: -1, max: 10));
        Assert.Empty(fake.VariablesRequests);
    }
}

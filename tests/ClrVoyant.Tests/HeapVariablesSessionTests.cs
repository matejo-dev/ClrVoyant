using ClrVoyant.Core;
using ClrVoyant.Inspection;
using ClrVoyant.Tests.Fakes;

namespace ClrVoyant.Tests;

/// <summary>
/// Heap-backed variablesReferences in the session (ADR-0014): one number space with the debugger's,
/// read through the heap reader at the stop that issued them, refused at any other stop.
/// </summary>
public class HeapVariablesSessionTests
{
    sealed class FakeHeapReader : IHeapReader
    {
        public List<(int Pid, long StopId, HeapReference Parent, int Offset, int Max)> Reads { get; } = new();

        // A Task expands into `this` (an object) and a primitive; the object into one field.
        public Page<HeapChild> ReadChildren(int pid, long stopId, HeapReference parent, int offset, int max, CancellationToken ct = default)
        {
            Reads.Add((pid, stopId, parent, offset, max));
            var page = new PageBuilder<HeapChild>(offset, max);
            if (parent.Kind == HeapReferenceKind.Task)
            {
                page.Add(new HeapChild("this", "{C}", "C", "0x50", new HeapReference(HeapReferenceKind.Object, 0x50)));
                page.Add(new HeapChild("n", "3", "System.Int32", null, null));
            }
            else page.Add(new HeapChild("_f", "1", "System.Int32", null, null));
            return page.Build();
        }
    }

    static (Session session, FakeDebugEngine engine, FakeHeapReader reader) Stopped()
    {
        var engine = new FakeDebugEngine();
        var reader = new FakeHeapReader();
        var s = new Session("s1", engine) { HeapReader = reader };
        engine.RaiseStopped(new("F.cs", 1, "breakpoint", 1));
        return (s, engine, reader);
    }

    [Fact]
    public async Task A_task_reference_is_read_from_the_heap_at_its_stop_and_its_children_expand_again()
    {
        var (s, engine, reader) = Stopped();
        var at = s.BeginHeapRead();
        int task = at.TaskReference(0x40);

        var page = await s.GetVariablesAsync(task, 0, 10);

        Assert.Equal(["this", "n"], page.Items.Select(v => v.Name));
        Assert.Equal(2, page.Total); // a heap read knows its total
        Assert.Equal("0x50", page.Items[0].Address);
        Assert.Equal(0, page.Items[1].VariablesReference); // nothing to expand
        Assert.Equal((engine.Pid, s.StopId, new HeapReference(HeapReferenceKind.Task, 0x40), 0, 10), reader.Reads.Single());

        var fields = await s.GetVariablesAsync(page.Items[0].VariablesReference, 0, 10);
        Assert.Equal(["_f"], fields.Items.Select(v => v.Name));
        Assert.Equal(new HeapReference(HeapReferenceKind.Object, 0x50), reader.Reads[1].Parent);
        Assert.Empty(engine.VariablesReferences); // the debugger was never asked
    }

    [Fact]
    public async Task One_object_gets_one_number_at_a_stop_and_numbers_never_collide_with_the_debuggers()
    {
        var (s, engine, _) = Stopped();
        var at = s.BeginHeapRead();
        int frame = (await s.GetStackTraceAsync(null, 0, 1))[0].Id;
        int locals = (await s.GetScopesAsync(frame))[0].VariablesReference;

        Assert.Equal(at.TaskReference(0x40), at.TaskReference(0x40));
        Assert.NotEqual(at.TaskReference(0x40), at.TaskReference(0x48));
        Assert.DoesNotContain(locals, new[] { at.TaskReference(0x40), at.TaskReference(0x48) });

        await s.GetVariablesAsync(locals, 0, 10); // a debugger reference still goes to the debugger
        Assert.Single(engine.VariablesReferences);
    }

    [Fact]
    public async Task A_heap_reference_from_an_earlier_stop_is_refused()
    {
        var (s, engine, reader) = Stopped();
        int task = s.BeginHeapRead().TaskReference(0x40);
        engine.RaiseStopped(new("F.cs", 2, "step", 1));

        var ex = await Assert.ThrowsAsync<ArgumentException>(() => s.GetVariablesAsync(task, 0, 10));
        Assert.Contains($"variablesReference {task} was not returned at the current stop of session 's1'", ex.Message);
        Assert.Empty(reader.Reads);
    }

    // A read that started before the target moved on issues into the map of the stop it read.
    [Fact]
    public async Task A_reference_issued_for_a_stop_that_has_passed_is_not_valid_at_the_next_one()
    {
        var (s, engine, _) = Stopped();
        var at = s.BeginHeapRead();
        engine.RaiseStopped(new("F.cs", 2, "step", 1));
        int late = at.TaskReference(0x40);

        await Assert.ThrowsAsync<ArgumentException>(() => s.GetVariablesAsync(late, 0, 10));
    }

    [Fact]
    public void A_heap_read_names_the_stop_it_reads_and_refuses_another()
    {
        var (s, _, _) = Stopped();
        var at = s.BeginHeapRead(s.StopId);
        Assert.Equal(s.StopId, at.StopId);
        Assert.Equal(1234, at.Pid);

        var ex = Assert.Throws<InvalidOperationException>(() => s.BeginHeapRead(s.StopId - 1));
        Assert.Equal(
            $"Stop {s.StopId - 1} is not the current stop of session 's1' (that is stop {s.StopId}): a heap address names a Task only at the stop it was read at. Call list_tasks or get_async_graph again.",
            ex.Message);
    }

    [Fact]
    public void A_heap_read_needs_a_stopped_target()
    {
        var s = new Session("s1", new FakeDebugEngine { State = SessionState.Running });
        Assert.Throws<InvalidOperationException>(() => s.BeginHeapRead());
    }

    [Fact]
    public async Task Without_a_heap_reader_a_heap_reference_cannot_be_read_and_says_so()
    {
        var engine = new FakeDebugEngine();
        var s = new Session("s1", engine);
        engine.RaiseStopped(new("F.cs", 1, "breakpoint", 1));
        int task = s.BeginHeapRead().TaskReference(0x40);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => s.GetVariablesAsync(task, 0, 10));
        Assert.Equal($"variablesReference {task} names an object on the heap, and this server has no heap reader to read it.", ex.Message);
    }

    [Fact]
    public async Task The_session_manager_hands_its_heap_reader_to_every_session()
    {
        var reader = new FakeHeapReader();
        await using var mgr = new SessionManager(() => new FakeDebugEngine(), reader);
        var info = await mgr.LaunchAsync(new LaunchRequest("a.dll"));
        Assert.Same(reader, mgr.Resolve(info.SessionId).HeapReader);
    }
}

/// <summary>How a state machine's fields are named and filtered, and how strings are shown.</summary>
public class HeapValueFormattingTests
{
    [Theory]
    [InlineData("<>4__this", "this")]
    [InlineData("<sku>5__2", "sku")]
    [InlineData("<cached>5__13", "cached")]
    [InlineData("sku", "sku")]                  // a parameter keeps its name
    [InlineData("<>8__1", "<>8__1")]            // a display class of captured locals: listed as stored
    [InlineData("<weird>x__1", "<weird>x__1")]  // a name that does not parse is never dropped or guessed
    public void A_state_machine_field_is_shown_under_its_source_name(string field, string shown)
        => Assert.Equal(shown, TaskInspector.SourceName(field));

    [Theory]
    [InlineData("<>1__state", true)]
    [InlineData("<>t__builder", true)]
    [InlineData("<>u__1", true)]
    [InlineData("<>s__3", true)]
    [InlineData("<>7__wrap1", true)]
    [InlineData("<>4__this", false)]
    [InlineData("<sku>5__2", false)]
    [InlineData("<>8__1", false)]
    [InlineData("quantity", false)]
    public void Only_the_compilers_bookkeeping_is_left_out(string field, bool bookkeeping)
        => Assert.Equal(bookkeeping, TaskInspector.IsBookkeeping(field));

    [Fact]
    public void A_string_is_quoted_and_escaped()
        => Assert.Equal("\"a\\\"b\\\\c\\nd\\te\\u0001\"", TaskInspector.Quote("a\"b\\c\nd\te\u0001"));

    [Fact]
    public void A_long_string_is_cut_and_says_so()
    {
        string shown = TaskInspector.Quote(new string('x', TaskInspector.MaxStringLength + 1));
        Assert.Equal($"\"{new string('x', TaskInspector.MaxStringLength)}\"... (first {TaskInspector.MaxStringLength} characters)", shown);
        Assert.Equal($"\"{new string('x', TaskInspector.MaxStringLength)}\"", TaskInspector.Quote(new string('x', TaskInspector.MaxStringLength)));
    }
}

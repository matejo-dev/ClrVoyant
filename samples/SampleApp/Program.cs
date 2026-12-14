using System.Diagnostics;
using System.Threading.Channels;

// A small, long-lived target for ClrVoyant integration tests. It holds a few
// Tasks in distinct states (rooted so they survive), then loops computing values
// in a method with locals. Useful for breakpoints, variable inspection, and the
// ClrMD Task enumeration.
var roots = new List<object>();

// WaitingForActivation: an async method awaiting a TCS that never completes.
var gate = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
roots.Add(gate);
roots.Add(AwaitForever(gate.Task));

// The waits below give the async tools one example of each way a wait chain can end.
// None of them ever completes while the tests run.

// A legitimate slow wait: an async method awaiting a long Task.Delay.
roots.Add(SlowWait());

// A wait on something that is not a Task: reading an empty channel awaits a ValueTask
// whose source is the channel's own operation object.
var channel = Channel.CreateUnbounded<int>();
roots.Add(channel);
roots.Add(ReadOne(channel.Reader));

// A ValueTask backed by a Task: what is awaited is that Task.
var valueTaskSource = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
roots.Add(valueTaskSource);
roots.Add(AwaitValueTask(valueTaskSource.Task));

// Two Tasks awaiting each other: each one's continuation chain leads back to itself.
var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
Task? first = null, second = null;
first = AwaitOther(() => second!, go.Task);
second = AwaitOther(() => first!, go.Task);
roots.Add(first);
roots.Add(second);
go.SetResult();

// One Task awaited by two async methods: it has several continuations.
var shared = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
roots.Add(shared);
roots.Add(AwaitForever(shared.Task));
roots.Add(AwaitForever(shared.Task));

// Async lambdas: one in the top-level program, one in a method of a named type.
Func<Task> lambdaInMain = async () => await Task.Delay(Timeout.Infinite);
roots.Add(lambdaInMain());
roots.Add(Workers.ReadInLambda(channel.Reader));

// A suspended async method with state to read from its Task (no frame exists for it): a
// parameter, a local kept across the await, and `this` with a field and a primary-constructor
// capture, which the debugger does not list but the heap read does.
var quantity = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
roots.Add(quantity);
roots.Add(new PriceCache(["SKU-1"]).PriceAsync("SKU-1", quantity.Task));

// Faulted: observed so it doesn't crash on exit.
var faulted = Task.Run(() => throw new InvalidOperationException("boom"));
try { await Task.WhenAny(faulted); } catch { }
roots.Add(faulted);
_ = faulted.Id; // reading Task.Id makes the runtime assign it: this one Task has an id on the heap

await Task.Delay(200); // let the awaits park

Console.WriteLine($"SampleApp PID={Process.GetCurrentProcess().Id}");

// Test hook: announce the PID the way a VSTEST_HOST_DEBUG test host does, so the debug_test flow
// can be driven with this app standing in for a real test run.
if (Environment.GetEnvironmentVariable("SAMPLE_ANNOUNCE_TESTHOST") is not null)
    Console.WriteLine($"Process Id: {Environment.ProcessId}, Name: SampleApp");

// Test hook: when set, run one thread to its end before the main loop (see ShortLivedThread).
if (Environment.GetEnvironmentVariable("SAMPLE_SHORT_LIVED_THREAD") is not null)
    ShortLivedThread.Run();

// Test hook: when set, exit right away with this code, so tests can check that the
// debugger reports the exit code and the stdout printed above.
if (Environment.GetEnvironmentVariable("SAMPLE_EXIT_CODE") is { } exitCode)
    return int.Parse(exitCode);

// Test hook: when set, the loop prints nothing, so the app keeps running after its stdout's reader
// is gone: its output went through netcoredbg, which may exit first (a launched session ended with
// terminate=false, or a launch netcoredbg abandoned).
bool quiet = Environment.GetEnvironmentVariable("SAMPLE_QUIET") is not null;

int i = 0;
while (true)
{
    int result = Calc.Compute(i);
    if (!quiet) Console.WriteLine($"tick {i} -> {result}");
    await Task.Delay(500);
    i++;
}

static async Task<int> AwaitForever(Task<int> gate) => await gate + 1;

static async Task SlowWait() => await Task.Delay(TimeSpan.FromHours(1));

static async Task<int> ReadOne(ChannelReader<int> reader) => await reader.ReadAsync();

static async Task<int> AwaitValueTask(Task<int> task) => await new ValueTask<int>(task);

static async Task AwaitOther(Func<Task> other, Task go)
{
    await go;
    await other();
}

static class Workers
{
    public static Task ReadInLambda(ChannelReader<int> reader)
    {
        Func<Task> read = async () => await reader.ReadAsync();
        return read();
    }
}

// A real method on a named type (NOT a top-level local function, whose compiled name
// is mangled): integration tests break here both by source line (the marker below)
// and by function name ("Calc.Compute"), the no-source path.
static class Calc
{
    public static int Compute(int n)
    {
        var probe = GetterProbe.Shared;
        int squared = n * n;
        int offset = squared + 7;   // BREAKPOINT-TARGET
        return offset;
    }
}

// An object whose property getter changes it: each read of Reads counts itself in _reads.
// Integration tests expand it to show that listing an object's children runs its getters.
sealed class GetterProbe
{
    public static readonly GetterProbe Shared = new();
    int _reads;
    public int Reads => ++_reads;
}

sealed class PriceCache(IReadOnlyList<string> known)
{
    readonly SemaphoreSlim _misses = new(1, 1);
    // One field of each kind of value the heap read formats or expands. They exist to be read
    // from the heap by the tests, never by the program.
#pragma warning disable CS0414 // assigned but never used
    readonly (decimal Price, DateTime At) _last = (9.99m, new DateTime(2026, 12, 14, 8, 30, 0, DateTimeKind.Utc));
    readonly TimeSpan _ttl = TimeSpan.FromMinutes(5);
    readonly Guid _id = new("0f8fad5b-d9cb-469f-a165-70867728950e");
    readonly DayOfWeek _closed = DayOfWeek.Sunday;
    readonly int[] _tiers = [1, 5, 10];
    readonly char _symbol = 'E';
    readonly bool _enabled = true;
    readonly double _rate = 0.25;
    readonly long _balance = -42;
#pragma warning restore CS0414

    public async Task<decimal> PriceAsync(string sku, Task<int> quantity)
    {
        decimal unit = known.Contains(sku) ? 12.5m : 0m;
        await _misses.WaitAsync();
        try { return unit * await quantity; }
        finally { _misses.Release(); }
    }
}

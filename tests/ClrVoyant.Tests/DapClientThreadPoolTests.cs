using System.Collections.Concurrent;
using System.IO.Pipes;
using ClrVoyant.Dap;

namespace ClrVoyant.Tests;

/// <summary>
/// An adapter's output must be read off the thread pool. On Windows a spawned netcoredbg's stdout and
/// stderr are synchronous pipes, and reading them with ReadAsync blocked one pool worker per stream
/// for the adapter's whole life: on a 4-core runner one session used up the pool, and awaited
/// responses resumed 9 to 78 s late (issue #45).
///
/// The test checks the cause, not the symptom: which thread each read runs on, and that it is a
/// blocking read on that thread rather than a ReadAsync (which on a synchronous handle borrows a pool
/// worker). Timing the symptom does not reproduce it reliably: the pool grows when nothing completes,
/// and the CI stalls needed other work completing meanwhile.
/// </summary>
public class DapClientThreadPoolTests
{
    [Fact]
    public async Task Stdout_and_stderr_are_read_with_blocking_reads_on_threads_outside_the_pool()
    {
        using var toClient = new AnonymousPipeServerStream(PipeDirection.Out);
        using var stderr = new AnonymousPipeServerStream(PipeDirection.Out);
        var stdoutReads = new RecordingStream(new AnonymousPipeClientStream(PipeDirection.In, toClient.ClientSafePipeHandle));
        var stderrReads = new RecordingStream(new AnonymousPipeClientStream(PipeDirection.In, stderr.ClientSafePipeHandle));
        using var client = new DapClient(stdoutReads, Stream.Null, stderrReads);
        var eventThreadIsPool = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Output += (_, _) => eventThreadIsPool.TrySetResult(Thread.CurrentThread.IsThreadPoolThread);
        client.Start();

        toClient.Write(Fakes.FakeAdapter.Frame(new { seq = 1, type = "event", @event = "output", body = new { category = "stdout", output = "hi" } }));
        toClient.Flush();
        stderr.Write("a line on stderr\n"u8);
        stderr.Flush();

        Assert.False(await eventThreadIsPool.Task.WaitAsync(Fakes.FakeAdapter.Bound), "events were raised on a thread-pool thread");
        foreach (var (name, reads) in new[] { ("stdout", stdoutReads), ("stderr", stderrReads) })
        {
            await reads.FirstRead.WaitAsync(Fakes.FakeAdapter.Bound);
            Assert.True(reads.Calls.All(c => c == "Read off the pool"),
                $"{name} was read with: {string.Join(", ", reads.Calls.Distinct())}");
        }
    }

    /// <summary>Records how and where each read is made, then passes it on.</summary>
    sealed class RecordingStream(Stream inner) : Stream
    {
        readonly TaskCompletionSource _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<string> Calls { get; } = new();
        public Task FirstRead => _first.Task;

        void Record(string how)
        {
            Calls.Enqueue($"{how} {(Thread.CurrentThread.IsThreadPoolThread ? "on a pool thread" : "off the pool")}");
            _first.TrySetResult();
        }

        public override int Read(byte[] buffer, int offset, int count) { Record("Read"); return inner.Read(buffer, offset, count); }
        public override int Read(Span<byte> buffer) { Record("Read"); return inner.Read(buffer); }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        { Record("ReadAsync"); return inner.ReadAsync(buffer, offset, count, ct); }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        { Record("ReadAsync"); return inner.ReadAsync(buffer, ct); }

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

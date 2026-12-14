using System.IO.Pipelines;
using ClrVoyant.Core;

namespace ClrVoyant.Server;

/// <summary>
/// A readable stream over <c>source</c> whose blocking reads run on one dedicated thread
/// (<see cref="ReaderThread"/>), so awaiting it holds no thread-pool worker.
///
/// Console streams on both OSes, and redirected process pipes on Windows, do not read
/// asynchronously: <c>ReadAsync</c> falls back to a blocking read on a pool worker, which an idle
/// peer keeps blocked for as long as it says nothing. The MCP SDK's stdio transport reads stdin that
/// way, for the server's whole life (measured on Windows by attaching to an idle server; see #54).
/// Here the thread copies <c>source</c> into a <see cref="Pipe"/>, and callers read the pipe, which
/// waits without a thread.
///
/// Disposing the returned stream does not dispose <c>source</c>: on Linux, closing a stream waits
/// for a blocking read in progress on it, and the reader thread may be in one for as long as the peer
/// stays silent. The thread is a background thread and ends when <c>source</c> ends, fails, or the
/// next read after disposal returns.
/// </summary>
internal static class ThreadedReadStream
{
    const int ReadSize = 4096;

    public static Stream Over(Stream source, string threadName) => Over(source, threadName, out _);

    /// <param name="copying">Completes when the reader thread has stopped copying.</param>
    public static Stream Over(Stream source, string threadName, out Task copying)
    {
        var pipe = new Pipe();
        copying = ReaderThread.Start(threadName, () => Pump(source, pipe.Writer));
        return pipe.Reader.AsStream();
    }

    static void Pump(Stream source, PipeWriter writer)
    {
        try
        {
            while (true)
            {
                int n = source.Read(writer.GetMemory(ReadSize).Span);
                if (n == 0) break;
                writer.Advance(n);
                // Blocks this thread, not a pool worker, while the reader is behind; returns
                // IsCompleted once the reader is done (disposed), which ends the copy.
                if (writer.FlushAsync().AsTask().GetAwaiter().GetResult().IsCompleted) break;
            }
            writer.Complete();
        }
        catch (Exception e) { writer.Complete(e); }
    }
}

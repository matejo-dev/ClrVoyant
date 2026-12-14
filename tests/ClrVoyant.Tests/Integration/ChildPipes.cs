using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipelines;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using ClrVoyant.Core;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// Reads the redirected pipes of the processes the tests start the way the product reads its own
/// since #45: blocking reads on dedicated threads (<see cref="ReaderThread"/>), never an awaited read
/// on the thread pool. On Windows those pipes are synchronous handles, and <c>ReadAsync</c> /
/// <c>ReadLineAsync</c> / <c>ReadToEndAsync</c> on one holds a pool worker until data arrives. A few
/// such reads use up the pool of a 4-core runner, and the stall they cause looks like #45 (#55).
/// </summary>
static class ChildPipes
{
    /// <summary>Everything <paramref name="reader"/> yields up to the end of the stream. The returned
    /// task completes when every process holding the pipe's write end has closed it.</summary>
    public static Task<string> ReadToEnd(StreamReader reader, string name)
    {
        string text = "";
        return ReaderThread.Start(name, () =>
        {
            try { text = reader.ReadToEnd(); }
            catch (Exception e) { text = $"<reading failed: {e.Message}>"; }
        }).ContinueWith(_ => text, TaskScheduler.Default);
    }

    static readonly ConditionalWeakTable<Process, ChannelReader<string>> s_stdoutLines = new();

    /// <summary>The lines of <paramref name="process"/>'s stdout, read by one dedicated thread per
    /// process, so successive calls continue where the last one stopped. The thread keeps draining the
    /// pipe until the process closes it, so a chatty process never blocks on a full pipe.</summary>
    public static ChannelReader<string> StdoutLines(Process process)
        => s_stdoutLines.GetValue(process, p =>
        {
            var lines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleWriter = true });
            ReaderThread.Start($"stdout reader of pid {p.Id}", () =>
            {
                try { while (p.StandardOutput.ReadLine() is { } line) lines.Writer.TryWrite(line); }
                finally { lines.Writer.TryComplete(); }
            });
            return lines.Reader;
        });

    /// <summary>The next line, or null once the stream has ended.</summary>
    public static async Task<string?> ReadLineAsync(this ChannelReader<string> lines, CancellationToken ct = default)
        => await lines.WaitToReadAsync(ct) && lines.TryRead(out var line) ? line : null;
}

/// <summary>
/// An MCP server started over stdio, as the SDK's <see cref="StdioClientTransport"/> would start it,
/// but with its stdout and stderr read on dedicated threads. The SDK's transport reads stdout with
/// <c>ReadLineAsync</c> and stderr with <c>BeginErrorReadLine</c>, which on Windows holds two pool
/// workers for the server's whole life (read in the SDK's 2.4.1 sources; see #55).
/// </summary>
sealed class StdioServer : IAsyncDisposable
{
    static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    const int StderrTailLines = 50;

    readonly Pipe _stdout = new();
    readonly ConcurrentQueue<string> _stderrTail = new();
    readonly Task _stdoutPump;
    readonly Task _stderrDrain;

    public Process Process { get; }

    public StdioServer(string command, IEnumerable<string> args, IReadOnlyDictionary<string, string?>? environment = null)
    {
        var psi = new ProcessStartInfo(command)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        foreach (var (k, v) in environment ?? new Dictionary<string, string?>()) psi.Environment[k] = v;
        Process = Process.Start(psi)!;

        _stdoutPump = ReaderThread.Start("MCP server stdout reader", PumpStdout);
        _stderrDrain = ReaderThread.Start("MCP server stderr reader", () =>
        {
            while (Process.StandardError.ReadLine() is { } line)
            {
                _stderrTail.Enqueue(line);
                while (_stderrTail.Count > StderrTailLines) _stderrTail.TryDequeue(out _);
            }
        });
    }

    // Copies the server's stdout into a Pipe, whose reading side the client awaits without holding
    // a thread. Flushing blocks this thread, not a pool worker, when the client falls behind.
    void PumpStdout()
    {
        var writer = _stdout.Writer;
        var source = Process.StandardOutput.BaseStream;
        try
        {
            while (true)
            {
                int n = source.Read(writer.GetMemory(4096).Span);
                if (n == 0) break;
                writer.Advance(n);
                if (writer.FlushAsync().AsTask().GetAwaiter().GetResult().IsCompleted) break;
            }
            writer.Complete();
        }
        catch (Exception e) { writer.Complete(e); }
    }

    /// <summary>Connect an MCP client. A failed handshake says what the server wrote to stderr.</summary>
    public async Task<McpClient> ConnectAsync(CancellationToken ct)
    {
        var transport = new StreamClientTransport(Process.StandardInput.BaseStream, _stdout.Reader.AsStream());
        try { return await McpClient.CreateAsync(transport, cancellationToken: ct); }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException(
                $"The MCP handshake with `{Process.StartInfo.FileName}` failed: {e.Message}\nIts stderr ended with:\n{string.Join('\n', _stderrTail)}", e);
        }
    }

    /// <summary>Close the server's stdin, give it 5 s to exit, then kill its tree: what the SDK's
    /// stdio transport does on dispose.</summary>
    public async ValueTask DisposeAsync()
    {
        try { Process.StandardInput.Close(); } catch { /* already gone */ }
        try { await Process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); } catch { /* killed below */ }
        try { Process.Kill(entireProcessTree: true); } catch { /* already gone */ }
        // Disposing the Process closes its pipes, and on Linux closing a pipe waits for a blocking read
        // in progress on it, which ends only when every holder of the write end has closed it (a
        // process outside the tree that inherited it can keep it open). Dispose once the readers end,
        // as the product does, so this never blocks.
        _ = Task.WhenAll(_stdoutPump, _stderrDrain).ContinueWith(_ => Process.Dispose(), TaskScheduler.Default);
    }
}

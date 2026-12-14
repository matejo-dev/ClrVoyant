using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace ClrVoyant.Dap;

/// <summary>
/// DIAGNOSTIC ONLY (not for merge): a timestamped trace of one netcoredbg connection, written when
/// CLRVOYANT_DIAG_TRACE_DIR names a folder. Every DAP message in both directions, netcoredbg's
/// stderr, and, while a request has waited more than 2 s, a sample of the state of netcoredbg and
/// of the processes around it every second. Used to see where launch time goes on Windows runners.
/// </summary>
internal sealed class DiagTrace : IDisposable
{
    internal static readonly string? Dir = Environment.GetEnvironmentVariable("CLRVOYANT_DIAG_TRACE_DIR") is { Length: > 0 } d ? d : null;

    /// <summary>Set by the tests: describes the processes around netcoredbg (its children, how many
    /// netcoredbg and dotnet processes run). Takes netcoredbg's pid.</summary>
    internal static Func<int, string>? Probe;

    /// <summary>Set by the tests: the test that is running, written in every trace's first line.</summary>
    internal static volatile string? CurrentTest;

    readonly StreamWriter _w;
    readonly Stopwatch _clock = Stopwatch.StartNew();
    readonly Process _proc;
    readonly Timer _timer;
    readonly Func<(int count, string? oldest, long oldestMs)> _pending;
    readonly object _gate = new();
    int _disposed;
    int _sampling;

    DiagTrace(Process proc, string file, Func<(int, string?, long)> pending)
    {
        _proc = proc;
        _pending = pending;
        _w = new StreamWriter(file, append: false, new UTF8Encoding(false)) { AutoFlush = true };
        Line("start", $"netcoredbg pid={proc.Id} test={CurrentTest ?? "?"} cpus={Environment.ProcessorCount}");
        _timer = new Timer(_ => Sample(), null, 1000, 1000);
    }

    internal static DiagTrace? TryStart(Process proc, Func<(int, string?, long)> pending)
    {
        if (Dir is null) return null;
        try
        {
            Directory.CreateDirectory(Dir);
            var file = Path.Combine(Dir, $"{DateTime.UtcNow:HHmmss.fff}-ncdbg{proc.Id}.log");
            return new DiagTrace(proc, file, pending);
        }
        catch { return null; }
    }

    internal long ElapsedMs => _clock.ElapsedMilliseconds;

    internal void Line(string kind, string text)
    {
        if (Volatile.Read(ref _disposed) == 1) return;
        var s = string.Create(CultureInfo.InvariantCulture,
            $"{DateTime.UtcNow:HH:mm:ss.fff} +{_clock.ElapsedMilliseconds,6} {kind,-6} {text}");
        lock (_gate)
        {
            try { _w.WriteLine(s); } catch { /* best effort */ }
        }
    }

    internal void Sent(byte[] frame) => Line("->", Cut(Encoding.UTF8.GetString(frame), 600));
    internal void Received(byte[] frame) => Line("<-", Cut(Encoding.UTF8.GetString(frame), 600));

    static string Cut(string s, int max)
    {
        s = s.Replace("\r", "\\r", StringComparison.Ordinal).Replace("\n", "\\n", StringComparison.Ordinal);
        return s.Length <= max ? s : s[..max] + $"...({s.Length} chars)";
    }

    void Sample()
    {
        // The probe can take longer than the 1 s period (WMI on Windows): never run two at once.
        if (Interlocked.Exchange(ref _sampling, 1) == 1) return;
        try
        {
            var (count, oldest, oldestMs) = _pending();
            if (count == 0 || oldestMs < 2000) return;
            var sb = new StringBuilder($"pending={count} oldest='{oldest}' waited={oldestMs}ms");
            try
            {
                _proc.Refresh();
                if (_proc.HasExited) sb.Append(" netcoredbg=exited");
                else sb.Append(CultureInfo.InvariantCulture,
                    $" netcoredbg cpu={(long)_proc.TotalProcessorTime.TotalMilliseconds}ms threads={_proc.Threads.Count}");
            }
            catch (Exception e) { sb.Append(" netcoredbg=? ").Append(e.GetType().Name); }
            if (Probe is { } probe)
            {
                try { sb.Append(" | ").Append(probe(_proc.Id)); }
                catch (Exception e) { sb.Append(" | probe failed: ").Append(e.Message); }
            }
            Line("probe", sb.ToString());
        }
        catch { /* best effort */ }
        finally { Volatile.Write(ref _sampling, 0); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _timer.Dispose();
        lock (_gate)
        {
            try { _w.WriteLine($"{DateTime.UtcNow:HH:mm:ss.fff} +{_clock.ElapsedMilliseconds,6} end"); _w.Dispose(); } catch { }
        }
    }
}

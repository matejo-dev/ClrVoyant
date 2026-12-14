namespace ClrVoyant.Core;

/// <summary>
/// Runs a loop of blocking reads from a child process's pipe on a dedicated thread, never on the
/// thread pool.
///
/// On Windows the redirected stdin/stdout/stderr of a <see cref="System.Diagnostics.Process"/> are
/// synchronous pipe handles: <c>ReadAsync</c> on them blocks a thread-pool worker until data arrives,
/// which for a debugger or a test driver that is mostly quiet means for its whole life. Two such
/// reads per netcoredbg process were enough to use up the pool of a 4-core machine, where it starts
/// with 4 workers: every awaited response, timer and continuation then waited 9 to 78 s for the pool
/// to grow (measured on GitHub's windows-latest runners; see issue #45). A dedicated thread blocks
/// only itself.
///
/// The loop must not do slow or blocking work inline: while it runs a handler, nothing drains the
/// pipe, and a child that fills the pipe blocks on its next write.
/// </summary>
public static class ReaderThread
{
    /// <summary>Start <paramref name="loop"/> on a new background thread named
    /// <paramref name="name"/>. The returned task completes when the loop returns or throws (its
    /// exception is not propagated: the loop handles its own errors).</summary>
    public static Task Start(string name, Action loop)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { loop(); }
            catch { /* the loop reports its own failures; an escaped one must not end the process */ }
            finally { done.TrySetResult(); }
        })
        {
            IsBackground = true,
            Name = name,
        };
        thread.Start();
        return done.Task;
    }
}

using System.Diagnostics;
using System.Text.RegularExpressions;
using ClrVoyant.Core;

namespace ClrVoyant.Server;

/// <summary>
/// Orchestrates the "debug a unit test" recipe behind a single call: runs
/// <c>dotnet test</c> with <c>VSTEST_HOST_DEBUG=1</c> (which makes the test host
/// print its PID and spin waiting for a debugger), parses that PID, and attaches
/// a debug session to it — which releases the wait. The <c>dotnet test</c> driver
/// process is tied to the session so it is killed when the session ends.
///
/// The call ends as soon as the outcome is known: the banner appears (attach), the driver
/// exits first (a failed build, no matching test: fails at once with its exit code and the end
/// of its output), the timeout passes, or the caller cancels. Unless the first happened, a driver that is still
/// running is killed together with everything it started.
/// </summary>
public sealed partial class TestDebugLauncher
{
    // How much of the driver's output an error carries: the end of a build log is where the errors are.
    const int OutputTailChars = 3000;
    const int OutputCaptureChars = 16 * 1024;

    /// <summary>Builds the command that runs the tests: project path, working directory, filter,
    /// configuration. A seam so the control flow around the process can be tested with a small
    /// real child process instead of a real <c>dotnet test</c>.</summary>
    internal delegate ProcessStartInfo StartInfoFactory(string projectPath, string workingDirectory, string? testName, string configuration);

    readonly SessionManager _sessions;
    readonly StartInfoFactory _startInfo;

    public TestDebugLauncher(SessionManager sessions) : this(sessions, DotnetTest) { }

    internal TestDebugLauncher(SessionManager sessions, StartInfoFactory startInfo)
    {
        _sessions = sessions;
        _startInfo = startInfo;
    }

    // The test host prints e.g. "Process Id: 12345, Name: testhost".
    [GeneratedRegex(@"Process Id:\s*(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex ProcessIdRegex();

    /// <summary>The test-host PID announced by an output line, or null if the line is not the banner.</summary>
    internal static int? ParseTestHostPid(string? line)
    {
        if (line is null) return null;
        var m = ProcessIdRegex().Match(line);
        return m.Success && int.TryParse(m.Groups[1].Value, out int pid) ? pid : null;
    }

    internal static ProcessStartInfo DotnetTest(string projectPath, string workingDirectory, string? testName, string configuration)
    {
        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("test");
        psi.ArgumentList.Add(projectPath);
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(configuration);
        if (!string.IsNullOrWhiteSpace(testName))
        {
            psi.ArgumentList.Add("--filter");
            psi.ArgumentList.Add(testName);
        }
        return psi;
    }

    public async Task<SessionInfo> LaunchAndAttachAsync(
        string testProject,
        string? testName,
        string configuration,
        TimeSpan timeout,
        CancellationToken ct = default)
    {
        string projectPath = Path.GetFullPath(testProject);
        string workingDir = Directory.Exists(projectPath)
            ? projectPath
            : Path.GetDirectoryName(projectPath) ?? Directory.GetCurrentDirectory();

        var psi = _startInfo(projectPath, workingDir, testName, configuration);
        // Make the test host suspend and announce its PID instead of running.
        psi.Environment["VSTEST_HOST_DEBUG"] = "1";

        var proc = new Process { StartInfo = psi };
        var pidTcs = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var output = new BoundedTextTail(OutputCaptureChars);

        // Runs on the reader threads: it must not block (see ReaderThread).
        void OnLine(string line)
        {
            output.Append(line + "\n");
            if (ParseTestHostPid(line) is { } pid) pidTcs.TrySetResult(pid);
        }

        var owned = new OwnedProcess(proc);
        Task[] readers = [];
        try
        {
            proc.Start();
            // Dedicated threads, not BeginOutputReadLine: on Windows these pipes are synchronous, and
            // reading them from the thread pool holds a pool worker each for the driver's whole life.
            // The banner can land on either stream.
            readers =
            [
                ReaderThread.Start("dotnet test stdout reader", () => ReadLines(proc.StandardOutput, OnLine)),
                ReaderThread.Start("dotnet test stderr reader", () => ReadLines(proc.StandardError, OnLine)),
            ];
            owned.Readers = readers;

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            Task exited = proc.WaitForExitAsync(CancellationToken.None);
            try
            {
                await Task.WhenAny(pidTcs.Task, exited).WaitAsync(cts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException(
                    $"'dotnet test' did not announce a test-host PID within {timeout.TotalSeconds:0}s. " +
                    "Ensure the project builds in Debug and that the test host honours VSTEST_HOST_DEBUG." +
                    Describe(output));
            }

            if (!pidTcs.Task.IsCompleted)
            {
                // The driver ended first, so there is no test host to attach to.
                await FlushOutputAsync(readers);
                throw new InvalidOperationException(
                    $"'dotnet test' exited with code {proc.ExitCode} before the test host announced its PID, so there is nothing to attach to. " +
                    "Usually the project failed to build, or no test matched the filter." +
                    Describe(output));
            }

            // NOTE: this is the first point where the debugger engine is needed. The engine is
            // resolved lazily on the first session start (see HostFactory.AddDebugServices), so a
            // missing or unfetchable netcoredbg surfaces only HERE, after `dotnet test` has already
            // built the project and started the suspended test host. The caller then pays for a full
            // build before learning the debugger cannot start, and the `finally` below has to kill
            // that tree. Checking the engine before starting `dotnet test` would fail fast, but
            // needs a way to resolve the engine without creating a session.
            var info = await _sessions.AttachAsync(await pidTcs.Task, ct);
            // Tie the driver process to the session so debug_stop cleans it up.
            _sessions.Resolve(info.SessionId).OwnedResource = owned;
            owned = null; // ownership transferred to the session
            return info;
        }
        finally
        {
            // If we never handed the process to a session (error, timeout, cancellation), kill it and
            // whatever it started.
            if (owned is not null) await owned.DisposeAsync();
        }
    }

    static void ReadLines(StreamReader reader, Action<string> onLine)
    {
        try
        {
            while (reader.ReadLine() is { } line) onLine(line);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { /* the driver is gone */ }
    }

    // The exit is known before the last lines of redirected output have been read: wait for them,
    // but not for ever (a grandchild that outlives the driver can keep the pipes open).
    static async Task FlushOutputAsync(Task[] readers)
    {
        try { await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(2)); }
        catch (TimeoutException) { /* what was read so far is what there is */ }
    }

    static string Describe(BoundedTextTail output)
    {
        string tail = output.GetTail(OutputTailChars).TrimEnd();
        return tail.Length == 0 ? " The command printed no output." : $" End of its output:\n{tail}";
    }

    /// <summary>Wraps the <c>dotnet test</c> driver process and kills the whole
    /// tree (driver + test host) when the owning session is disposed.</summary>
    sealed class OwnedProcess : IAsyncDisposable
    {
        readonly Process _proc;
        public OwnedProcess(Process proc) => _proc = proc;

        /// <summary>The threads reading the driver's output. Process.Dispose closes the streams
        /// they may be blocked on, which on Linux waits for the blocking read: so it waits for them
        /// to end (the kill below normally ends them at once).</summary>
        public Task[] Readers { get; set; } = [];

        public ValueTask DisposeAsync()
        {
            try
            {
                if (!_proc.HasExited) _proc.Kill(entireProcessTree: true);
            }
            catch { /* already gone */ }
            finally
            {
                _ = Task.WhenAll(Readers).ContinueWith(_ =>
                {
                    try { _proc.Dispose(); } catch { /* best effort */ }
                }, TaskScheduler.Default);
            }
            return ValueTask.CompletedTask;
        }
    }
}

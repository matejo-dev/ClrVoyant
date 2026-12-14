using ClrVoyant.Core;
using ClrVoyant.Dap;
using ClrVoyant.Inspection;
using ClrVoyant.Server.Tools;

namespace ClrVoyant.Tests.Integration;

/// <summary>
/// Launches SampleApp under a real netcoredbg-backed engine and stops it at the
/// BREAKPOINT-TARGET line. Shared (IClassFixture) across read-only inspection
/// tests so we pay the launch cost once. The sample runs from the launch until the breakpoint
/// binds, so the stop is in whichever loop iteration runs then: values that depend on the
/// iteration (n, squared) are not known to the tests.
/// </summary>
public sealed class DebugSessionFixture : IAsyncLifetime
{
    public SessionManager Mgr { get; private set; } = default!;
    public TaskInspector Inspector { get; } = new();
    public StopOutcome Stop { get; private set; } = default!;

    public async Task InitializeAsync()
    {
        Mgr = new SessionManager(() => new DapEngine(TestPaths.Netcoredbg));
        Mgr.DebuggeeEnded += Inspector.Evict;
        await LifecycleTools.DebugLaunch(Mgr, TestPaths.SampleAppDll);
        await BreakpointTools.SetBreakpoint(Mgr, TestPaths.SampleAppSrc, TestPaths.BreakpointLine);
        Stop = await ExecutionTools.Continue(Mgr, threadId: null, timeoutMs: 20000);
    }

    public async Task DisposeAsync()
    {
        try { await LifecycleTools.DebugStop(Mgr); } catch { }
        await Mgr.DisposeAsync();
        Inspector.Dispose();
    }
}

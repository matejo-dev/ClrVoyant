using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace ClrVoyant.Tests;

/// <summary>
/// The environment the test host hands down to every process the tests start: netcoredbg, and
/// through it the debuggees, which inherit its environment.
/// </summary>
static class ChildProcessEnvironment
{
    // A test assembly is a library to the analyzers, but this initializer is the only point that
    // runs before any test starts a process.
#pragma warning disable CA2255 // ModuleInitializer in a library
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Apply()
    {
        // On linux-arm64 a debuggee launched under a debugger sometimes crashes at startup: a
        // SIGSEGV on its finalizer thread, reported by netcoredbg as exit code 1. It is a runtime
        // bug: when a debugger is attached, the runtime reads memory it may not access while it
        // follows that thread's first call (https://github.com/dotnet/runtime/issues/139287, and
        // https://github.com/matejo-dev/ClrVoyant/issues/44). With DOTNET_TieredCompilation=0 it
        // did not happen in 200 launches, against 6 in 200 with it on: the setting changes the
        // odds, it does not remove the cause.
        // NOTE: on arm64 the tests therefore no longer run debuggees the way users run them by
        // default; this hides the crash from CI, including whether it gets worse or gets fixed.
        // Only processes started from here on see the variable: the test host itself is unaffected.
        if (OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.Arm64
            && Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") is null)
            Environment.SetEnvironmentVariable("DOTNET_TieredCompilation", "0");
    }
}

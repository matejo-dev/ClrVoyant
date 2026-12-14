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
        // On linux-arm64 a debuggee launched under netcoredbg sometimes crashes at startup with
        // a stack overflow in a runtime thread (SIGSEGV), which netcoredbg reports as exit code 1.
        // It needs tiered compilation on: with DOTNET_TieredCompilation=0 it did not happen in 200
        // launches, against 6 in 200 with it on. The defect is in the runtime or netcoredbg, not in
        // ClrVoyant; see https://github.com/matejo-dev/ClrVoyant/issues/44.
        // NOTE: on arm64 the tests therefore no longer run debuggees the way users run them by
        // default; this hides the crash from CI, including whether it gets worse or gets fixed.
        // Only processes started from here on see the variable: the test host itself is unaffected.
        if (OperatingSystem.IsLinux() && RuntimeInformation.OSArchitecture == Architecture.Arm64
            && Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") is null)
            Environment.SetEnvironmentVariable("DOTNET_TieredCompilation", "0");
    }
}

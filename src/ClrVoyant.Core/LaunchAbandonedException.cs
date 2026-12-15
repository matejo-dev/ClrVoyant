namespace ClrVoyant.Core;

/// <summary>
/// The debugger abandoned a launch because the program's runtime did not reach it within the
/// debugger's startup limit (netcoredbg: a fixed 5 s, which also covers the debugger starting its
/// own copy of the program's runtime). Ending the failed session ends what the launch started.
/// A first start of a runtime on a machine whose disk is slow, or busy, can take longer than the
/// limit; a new attempt in a new debugger finds that runtime's files cached, which is why
/// <see cref="SessionManager.LaunchAsync"/> makes one (#61).
/// </summary>
public sealed class LaunchAbandonedException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

using System;

namespace Ankus.CompilerServices;

/// <summary>
/// Holds the backend state that callbacks bind and raw native calls check, so either finds all of it with one
/// thread-static read.
/// </summary>
/// <remarks>
/// Each thread-static field costs a lookup of its own, which in a Native AOT shared library is a call into the C
/// library's thread-local storage. A generated callback used to make seven of them to bind its backend, configuration,
/// logging and memory capabilities and restore them, and a raw call four before it entered PostgreSQL.
/// </remarks>
internal sealed class NativeThread
{
    /// <summary>
    /// The innermost callback's guarded backend entry point, or zero outside a callback.
    /// </summary>
    internal nint _execute;

    /// <summary>
    /// How many callbacks with a backend binding are active on this thread.
    /// </summary>
    internal int _callbackDepth;

    /// <summary>
    /// How many of those callbacks may only release resources while a query aborts.
    /// </summary>
    internal int _abortCleanupDepth;

    /// <summary>
    /// The innermost open SPI session, or null.
    /// </summary>
    internal SpiSession? _session;

    /// <summary>
    /// The innermost configuration scope's native read entry point, or zero.
    /// </summary>
    internal nint _gucRead;

    /// <summary>
    /// How many configuration scopes are active on this thread.
    /// </summary>
    internal int _gucDepth;

    /// <summary>
    /// The innermost logging scope's native entry point, or zero.
    /// </summary>
    internal nint _log;

    /// <summary>
    /// How many logging scopes are active on this thread.
    /// </summary>
    internal int _logDepth;

    /// <summary>
    /// The logging depth whose cleanup callback carries terminal diagnostics through its memory capability.
    /// </summary>
    internal int _memoryTerminalLogDepth;

    /// <summary>
    /// The active callback's native capability, or zero outside a callback.
    /// </summary>
    internal nint _api;

    /// <summary>
    /// How many generated callbacks are active on this thread.
    /// </summary>
    internal int _depth;

    /// <summary>
    /// The lease for buffers retained until the innermost callback exits.
    /// </summary>
    internal NativeBorrowScope? _borrowScope;

    /// <summary>
    /// The innermost guarded scope, whose failure blocks further SQL and raw native work.
    /// </summary>
    internal NativeSubtransaction.Invocation? _invocation;

    /// <summary>
    /// The most recently acquired spinlock guard that is still held.
    /// </summary>
    internal NativeSpinLockLease? _spinLease;

    /// <summary>
    /// How many scoped lightweight-lock accesses are in progress.
    /// </summary>
    internal int _sharedBorrows;

    /// <summary>
    /// Gets this thread's state, or null before the thread first enters a callback or takes a lease.
    /// </summary>
    [field: ThreadStatic]
    internal static NativeThread? Current
    {
        get;
        private set;
    }

    /// <summary>
    /// Gets this thread's state, creating it on first use.
    /// </summary>
    internal static NativeThread Get() => Current ??= new NativeThread();

    /// <summary>
    /// Gets the failure of the innermost guarded scope when the current callback runs that scope's work, or null.
    /// </summary>
    /// <remarks>
    /// A callback that PostgreSQL enters during the scope's work, such as a hook or an invalidation callback, has its
    /// own native recovery frame, and the statement that entered it may roll back its own failure. The scope's failure
    /// therefore applies only at the callback depth where the scope started.
    /// </remarks>
    internal Exception? ScopeFailure => _invocation is { Failure: { } failure } invocation && invocation.Depth == _depth ? failure : null;
}

using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace Ankus.CompilerServices;

/// <summary>
/// Binds a generated callback's native capabilities to the backend thread and restores the enclosing ones.
/// </summary>
/// <remarks>
/// Entering costs one thread-static read and leaving costs none, against one for each binding entered or left
/// separately. The scope binds exactly what the separate <see cref="NativeBackend"/>, <see cref="NativeGuc"/>,
/// <see cref="NativeLog"/> and <see cref="NativeMemoryContext"/> entries bind, and leaves in the reverse order.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public struct NativeCallbackScope
{
    private NativeThread? _thread;
    private nint _execute;
    private nint _read;
    private nint _log;
    private nint _api;
    private bool _abortCleanup;
    private bool _configured;

    /// <summary>
    /// Enters a callback's backend and memory capabilities, as a SQL function, trigger or type callback binds them.
    /// </summary>
    /// <param name="execute">The native guarded backend entry point.</param>
    /// <param name="memory">The callback-scoped native memory envelope.</param>
    /// <param name="abortCleanup">Whether this scope may only release resources while a query aborts.</param>
    /// <returns>The scope to leave with <see cref="Exit"/> in the matching finally block.</returns>
    /// <remarks>
    /// This raw transport contract requires an explicit unsafe context.
    /// Use the matching dispatcher's live bindings, and leave the scope before any enclosing one.
    /// </remarks>
    [NativeUnsafeAccess]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static NativeCallbackScope Enter(nint execute, nint memory, bool abortCleanup = false)
    {
        NativeThread thread = NativeThread.Get();
        NativeCallbackScope scope = default;
        scope._thread = thread;
        scope._execute = thread._execute;
        scope._api = thread._api;
        scope._abortCleanup = abortCleanup;
        thread._execute = execute;
        thread._callbackDepth++;
        if (abortCleanup)
        {
            thread._abortCleanupDepth++;
        }

        thread._api = memory;
        thread._depth++;
        return scope;
    }

    /// <summary>
    /// Enters a callback's backend, configuration, logging and memory capabilities, as a hook or configuration
    /// callback binds them.
    /// </summary>
    /// <param name="execute">The native guarded backend entry point, or zero outside a transaction.</param>
    /// <param name="read">The native configuration read entry point, or zero for a disabled scope.</param>
    /// <param name="log">The guarded native logging entry point, or zero to disable logging.</param>
    /// <param name="memory">The callback-scoped native memory envelope.</param>
    /// <returns>The scope to leave with <see cref="Exit"/> in the matching finally block.</returns>
    /// <remarks>
    /// This raw transport contract requires an explicit unsafe context.
    /// Use the matching dispatcher's live bindings, and leave the scope before any enclosing one.
    /// </remarks>
    [NativeUnsafeAccess]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static NativeCallbackScope Enter(nint execute, nint read, nint log, nint memory)
    {
        NativeThread thread = NativeThread.Get();
        NativeCallbackScope scope = default;
        scope._thread = thread;
        scope._execute = thread._execute;
        scope._read = thread._gucRead;
        scope._log = thread._log;
        scope._api = thread._api;
        scope._configured = true;
        thread._execute = execute;
        thread._callbackDepth++;
        thread._gucRead = read;
        thread._gucDepth++;
        thread._log = log;
        thread._logDepth++;
        thread._api = memory;
        thread._depth++;
        return scope;
    }

    /// <summary>
    /// Gets the thread state this scope entered, or null when it entered nothing.
    /// </summary>
    internal readonly NativeThread? Thread => _thread;

    /// <summary>
    /// Restores the capabilities this scope replaced, expiring buffers borrowed for its callback first. A scope that
    /// entered nothing leaves nothing.
    /// </summary>
    /// <remarks>
    /// This raw transport contract requires an explicit unsafe context.
    /// </remarks>
    [NativeUnsafeAccess]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public readonly void Exit()
    {
        if (_thread is not { } thread)
        {
            return;
        }

        if (thread._borrowScope is { } borrows && borrows.Depth == thread._depth)
        {
            borrows.Expire();
            thread._borrowScope = borrows.Parent;
        }

        thread._api = _api;
        thread._depth--;
        if (_configured)
        {
            thread._log = _log;
            thread._logDepth--;
            thread._gucRead = _read;
            thread._gucDepth--;
        }

        thread._execute = _execute;
        thread._callbackDepth--;
        if (_abortCleanup)
        {
            thread._abortCleanupDepth--;
        }
    }
}

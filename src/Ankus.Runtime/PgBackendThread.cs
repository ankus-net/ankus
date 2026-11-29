using System;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Reports whether code runs on the PostgreSQL backend thread inside a callback, the only place PostgreSQL may be called.
/// </summary>
/// <remarks>
/// Ankus checks this itself before every call into PostgreSQL, as pgrx's guards do. Use these members when code is about
/// to rely on that thread for something Ankus doesn't check, such as handing a backend-only object to other code.
/// </remarks>
public static class PgBackendThread
{
    /// <summary>
    /// Gets whether the calling thread is the backend thread inside an active PostgreSQL callback.
    /// </summary>
    public static bool IsActive => NativeMemoryContext.HasApi;

    /// <summary>
    /// Throws unless the calling thread is the backend thread inside an active PostgreSQL callback, as pgrx's
    /// <c>assert_active_thread()</c> panics.
    /// </summary>
    /// <exception cref="InvalidOperationException">The calling thread is another thread, or no callback is active.</exception>
    public static void AssertActive()
    {
        if (!IsActive)
        {
            throw new InvalidOperationException("PostgreSQL APIs can only be used on the active PostgreSQL backend thread.");
        }
    }
}

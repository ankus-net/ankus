namespace Ankus.CompilerServices;

/// <summary>
/// Initializes and acquires PostgreSQL lightweight locks that live in dynamic shared memory, such as a parallel scan's.
/// </summary>
internal static unsafe class NativeDsmLock
{
    /// <summary>
    /// Initializes a lock with a tranche and marks it as initialized.
    /// </summary>
    /// <param name="address">The lock's storage, whose value follows at byte 64.</param>
    /// <param name="tranche">The tranche's ID.</param>
    internal static void Initialize(void* address, int tranche)
    {
        NativeMemoryRequest request = new()
        {
            _operation = NativeMemoryOperation.SharedMemory,
            _flags = 18,
            _context = (nint)address,
            _other = tranche,
        };
        NativeMemoryContext.Invoke(ref request, out _);
    }

    /// <summary>
    /// Acquires a lock initialized with a tranche, as a lease the callback releases if the caller doesn't.
    /// </summary>
    /// <param name="address">The lock's storage.</param>
    /// <param name="tranche">The tranche it must have been initialized with.</param>
    /// <param name="exclusive">Whether the lease permits writes.</param>
    /// <returns>The acquired lease.</returns>
    internal static NativeSharedMemoryLease Acquire(void* address, int tranche, bool exclusive)
    {
        NativeBorrowScope scope = NativeMemoryContext.BorrowScope;
        var lease = new NativeSharedMemoryLease(scope, (nint)address, operations: 10);
        scope.Register(lease);
        NativeMemoryRequest request = new()
        {
            _operation = NativeMemoryOperation.SharedMemory,
            _flags = exclusive ? 12 : 11,
            _context = (nint)address,
            _other = tranche,
        };
        try
        {
            NativeMemoryContext.Invoke(ref request, out NativeMemoryResult result);
            lease.Acquired(result._value);
            return lease;
        }
        catch
        {
            scope.Unregister(lease);
            throw;
        }
    }
}

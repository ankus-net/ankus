using System;
using System.Runtime.CompilerServices;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Gives one process's parallel custom scan the shared memory the leader and workers coordinate through.
/// </summary>
/// <typeparam name="TShared">The shared memory's layout.</typeparam>
/// <remarks>
/// PostgreSQL owns the memory and frees it when the parallel scan ends; the handle stops working at that point.
/// </remarks>
public sealed unsafe class PgCustomScanSharedMemory<TShared> : IPgCustomScanSharedMemory
    where TShared : unmanaged
{
    private TShared* _address;

    /// <summary>
    /// Wraps PostgreSQL's dynamic shared memory for the scan.
    /// </summary>
    /// <param name="address">The memory's address, aligned for any value.</param>
    internal PgCustomScanSharedMemory(TShared* address) => _address = address;

    /// <summary>
    /// Gets the shared memory. Update fields that several processes write with <see cref="PgAtomicValue{T}"/>
    /// operations.
    /// </summary>
    /// <exception cref="ObjectDisposedException">The parallel scan has ended.</exception>
    public ref TShared Value
    {
        get
        {
            ObjectDisposedException.ThrowIf(_address == null, this);
            return ref *_address;
        }
    }

    /// <summary>
    /// Acquires shared read access to a lock in the shared memory, waiting for an exclusive writer to release it.
    /// </summary>
    /// <typeparam name="T">The value the lock protects.</typeparam>
    /// <param name="select">Selects the lock's field, such as <c>static (ref Shared shared) =&gt; ref shared.Counter</c>.</param>
    /// <returns>A callback-scoped shared guard.</returns>
    /// <exception cref="ObjectDisposedException">The parallel scan has ended.</exception>
    /// <exception cref="ArgumentException">The selected lock isn't in this shared memory.</exception>
    /// <exception cref="PgException">The lock wasn't initialized, or this process already holds it.</exception>
    public PgLwLockShareGuard<T> Share<T>(PgDsmLwLockSelector<TShared, T> select) where T : unmanaged
        => new(NativeDsmLock.Acquire(Lock(select), Tranche(select), exclusive: false));

    /// <summary>
    /// Acquires exclusive read/write access to a lock in the shared memory, waiting for all other holders to release it.
    /// </summary>
    /// <typeparam name="T">The value the lock protects.</typeparam>
    /// <param name="select">Selects the lock's field, such as <c>static (ref Shared shared) =&gt; ref shared.Counter</c>.</param>
    /// <returns>A callback-scoped exclusive guard.</returns>
    /// <exception cref="ObjectDisposedException">The parallel scan has ended.</exception>
    /// <exception cref="ArgumentException">The selected lock isn't in this shared memory.</exception>
    /// <exception cref="PgException">The lock wasn't initialized, or this process already holds it.</exception>
    public PgLwLockExclusiveGuard<T> Exclusive<T>(PgDsmLwLockSelector<TShared, T> select) where T : unmanaged
        => new(NativeDsmLock.Acquire(Lock(select), Tranche(select), exclusive: true));

    /// <inheritdoc />
    void IPgCustomScanSharedMemory.Detach() => _address = null;

    /// <summary>
    /// Finds the selected lock and checks that it lies inside the shared memory.
    /// </summary>
    private PgDsmLwLock<T>* Lock<T>(PgDsmLwLockSelector<TShared, T> select) where T : unmanaged
    {
        ArgumentNullException.ThrowIfNull(select);
        var address = (PgDsmLwLock<T>*)Unsafe.AsPointer(ref select(ref Value));
        if ((byte*)address < (byte*)_address || (byte*)(address + 1) > (byte*)(_address + 1))
        {
            throw new ArgumentException("The selected lock must be a field of the scan's shared memory.", nameof(select));
        }

        return address;
    }

    // The tranche the lock was initialized with follows PostgreSQL's lock, at byte 56.
    private int Tranche<T>(PgDsmLwLockSelector<TShared, T> select) where T : unmanaged => *(int*)((byte*)Lock(select) + 56);
}

/// <summary>
/// Selects a <see cref="PgDsmLwLock{T}"/> field of a parallel custom scan's shared memory.
/// </summary>
/// <typeparam name="TShared">The shared memory's layout.</typeparam>
/// <typeparam name="T">The value the lock protects.</typeparam>
/// <param name="shared">The shared memory.</param>
/// <returns>The lock's field.</returns>
public delegate ref PgDsmLwLock<T> PgDsmLwLockSelector<TShared, T>(ref TShared shared) where TShared : unmanaged where T : unmanaged;

/// <summary>
/// Detaches a parallel custom scan's shared memory without knowing its layout.
/// </summary>
internal interface IPgCustomScanSharedMemory
{
    /// <summary>
    /// Stops the handle from reaching memory PostgreSQL is about to free.
    /// </summary>
    void Detach();
}

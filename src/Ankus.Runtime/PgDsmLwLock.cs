using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Holds a PostgreSQL lightweight lock and the value it protects inside dynamic shared memory, such as a parallel custom
/// scan's, as pgrx's <c>DsmLwLock</c> does.
/// </summary>
/// <typeparam name="T">The unmanaged value the lock protects.</typeparam>
/// <remarks>
/// Declare it as a field of the shared memory's layout, initialize it in place in
/// <see cref="IPgParallelCustomScan{TState, TShared}.InitializeShared"/>, and acquire it through
/// <see cref="PgCustomScanSharedMemory{TShared}.Share{T}"/> or <see cref="PgCustomScanSharedMemory{TShared}.Exclusive{T}"/>.
/// The first 64 bytes hold PostgreSQL's lock; the value follows them.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public struct PgDsmLwLock<T> where T : unmanaged
{
    private PgDsmLwLockStorage _lock;
    private T _value;

    /// <summary>
    /// Initializes the lock in place with a registered tranche and sets its value. Call it on the field in shared memory;
    /// a copy initializes only the copy.
    /// </summary>
    /// <param name="tranche">The registered tranche.</param>
    /// <param name="value">The initial value.</param>
    /// <exception cref="InvalidOperationException">The tranche isn't registered, or no backend callback is active.</exception>
    public unsafe void Initialize(PgDsmLwLockTranche tranche, T value)
    {
        ArgumentNullException.ThrowIfNull(tranche);
        if (Unsafe.ByteOffset(ref Unsafe.As<PgDsmLwLockStorage, byte>(ref _lock), ref Unsafe.As<T, byte>(ref _value)) != 64)
        {
            throw new NotSupportedException("A dynamic shared-memory lock's value needs an alignment of at most 64 bytes.");
        }

        NativeDsmLock.Initialize(Unsafe.AsPointer(ref this), tranche.Id);
        _value = value;
    }
}

/// <summary>
/// Reserves PostgreSQL's lock and the tranche it was initialized with.
/// </summary>
[InlineArray(8)]
internal struct PgDsmLwLockStorage
{
    private long _element;
}

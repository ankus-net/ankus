using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Embeds one atomic scalar in an unmanaged shared aggregate.
/// </summary>
/// <typeparam name="T">A primitive or enum type supported by Interlocked.</typeparam>
/// <remarks>
/// Operate directly on a field of the readonly reference supplied by a shared reader. Copying this
/// value snapshots its current storage into an independent value. Each value occupies eight bytes and must be
/// eight-byte aligned; packed unaligned layouts are rejected. <see cref="Value"/>, <see cref="Exchange"/>,
/// <see cref="CompareExchange"/> and the updates in <see cref="PgAtomicValue"/> are full barriers, as Interlocked
/// operations are. <see cref="ReadAcquire"/> and <see cref="WriteRelease"/> order only one side, as
/// <see cref="Volatile.Read(ref readonly long)"/> and <see cref="Volatile.Write(ref long, long)"/> do, and match
/// pgrx's <c>Ordering::Acquire</c> loads and <c>Ordering::Release</c> stores.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
public readonly struct PgAtomicValue<T> where T : unmanaged
{
    private readonly long _storage;

    /// <summary>
    /// Creates an inline atomic scalar with the supplied bits.
    /// </summary>
    /// <param name="value">The initial scalar.</param>
    public PgAtomicValue(T value)
    {
        NativeAtomicScalar.Validate<T>();
        _storage = 0;
        Unsafe.As<long, T>(ref _storage) = value;
    }

    /// <summary>
    /// Gets the scalar atomically without copying its containing storage, after a full barrier.
    /// </summary>
    /// <remarks>
    /// The read doesn't write the storage, so processes reading the same value don't take its cache line from each other.
    /// </remarks>
    public T Value => NativeAtomicScalar.Read(ref GetReference());

    /// <summary>
    /// Gets the scalar atomically with acquire ordering: no later read or write moves before it.
    /// </summary>
    /// <returns>The current value.</returns>
    /// <remarks>
    /// Pair it with <see cref="WriteRelease"/> when one writer publishes data that readers check, as PostgreSQL's
    /// <c>pg_atomic_read_u64</c> followed by <c>pg_read_barrier</c> does. On x64 it costs the same as an ordinary read.
    /// </remarks>
    public T ReadAcquire() => NativeAtomicScalar.ReadAcquire(ref GetReference());

    /// <summary>
    /// Stores the scalar atomically with release ordering: no earlier read or write moves after it.
    /// </summary>
    /// <param name="value">The value to store.</param>
    /// <remarks>
    /// A later read on another processor can still see an older value until the store reaches it; use
    /// <see cref="Exchange"/> when the store must be ordered before this processor's later reads.
    /// </remarks>
    public void WriteRelease(T value) => NativeAtomicScalar.WriteRelease(ref GetReference(), value);

    /// <summary>
    /// Atomically replaces the scalar and returns its previous value.
    /// </summary>
    /// <param name="value">The replacement value.</param>
    /// <returns>The value before replacement.</returns>
    public T Exchange(T value) => Interlocked.Exchange(ref GetReference(), value);

    /// <summary>
    /// Replaces the scalar when its bits match the comparand and returns its previous value.
    /// </summary>
    /// <param name="value">The replacement value when comparison succeeds.</param>
    /// <param name="comparand">The exact required bit pattern.</param>
    /// <returns>The value before comparison, whether or not replacement occurred.</returns>
    public T CompareExchange(T value, T comparand) => Interlocked.CompareExchange(ref GetReference(), value, comparand);

    /// <summary>
    /// Gets aligned inline storage only for the duration of the caller's operation.
    /// </summary>
    /// <returns>The supported scalar storage.</returns>
    internal unsafe ref T GetReference()
    {
        NativeAtomicScalar.Validate<T>();
        ref long storage = ref Unsafe.AsRef(in _storage);
        if ((nuint)Unsafe.AsPointer(ref storage) % sizeof(long) != 0)
        {
            throw new InvalidOperationException("Inline PostgreSQL atomic values require eight-byte alignment.");
        }

        return ref Unsafe.As<long, T>(ref storage);
    }
}

using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Supplies wrapping arithmetic and bitwise updates for inline PostgreSQL atomic values.
/// </summary>
public static class PgAtomicValue
{
    /// <summary>
    /// Adds an integer with wrapping overflow and returns the updated value.
    /// </summary>
    /// <typeparam name="T">A supported unmanaged binary integer.</typeparam>
    /// <param name="storage">The original inline storage, passed by readonly reference.</param>
    /// <param name="value">The amount to add.</param>
    /// <returns>The sum stored by this operation.</returns>
    public static T Add<T>(this in PgAtomicValue<T> storage, T value) where T : unmanaged, IBinaryInteger<T>
    {
        ref T target = ref storage.GetReference();
        if (Unsafe.SizeOf<T>() == sizeof(int))
        {
            return Unsafe.BitCast<int, T>(Interlocked.Add(ref Unsafe.As<T, int>(ref target), Unsafe.BitCast<T, int>(value)));
        }

        if (Unsafe.SizeOf<T>() == sizeof(long))
        {
            return Unsafe.BitCast<long, T>(Interlocked.Add(ref Unsafe.As<T, long>(ref target), Unsafe.BitCast<T, long>(value)));
        }

        return Apply(ref target, value, static (current, operand) => unchecked(current + operand), returnNew: true);
    }

    /// <summary>
    /// Subtracts an integer with wrapping overflow and returns the updated value.
    /// </summary>
    /// <typeparam name="T">A supported unmanaged binary integer.</typeparam>
    /// <param name="storage">The original inline storage.</param>
    /// <param name="value">The amount to subtract.</param>
    /// <returns>The difference stored by this operation.</returns>
    public static T Subtract<T>(this in PgAtomicValue<T> storage, T value) where T : unmanaged, IBinaryInteger<T>
    {
        ref T target = ref storage.GetReference();
        if (Unsafe.SizeOf<T>() == sizeof(int))
        {
            return Unsafe.BitCast<int, T>(Interlocked.Add(ref Unsafe.As<T, int>(ref target), unchecked(-Unsafe.BitCast<T, int>(value))));
        }

        if (Unsafe.SizeOf<T>() == sizeof(long))
        {
            return Unsafe.BitCast<long, T>(Interlocked.Add(ref Unsafe.As<T, long>(ref target), unchecked(-Unsafe.BitCast<T, long>(value))));
        }

        return Apply(ref target, value, static (current, operand) => unchecked(current - operand), returnNew: true);
    }

    /// <summary>
    /// Adds one with wrapping overflow and returns the updated value.
    /// </summary>
    /// <typeparam name="T">A supported unmanaged binary integer.</typeparam>
    /// <param name="storage">The original inline storage.</param>
    /// <returns>The incremented value.</returns>
    public static T Increment<T>(this in PgAtomicValue<T> storage) where T : unmanaged, IBinaryInteger<T>
        => storage.Add(T.One);

    /// <summary>
    /// Subtracts one with wrapping overflow and returns the updated value.
    /// </summary>
    /// <typeparam name="T">A supported unmanaged binary integer.</typeparam>
    /// <param name="storage">The original inline storage.</param>
    /// <returns>The decremented value.</returns>
    public static T Decrement<T>(this in PgAtomicValue<T> storage) where T : unmanaged, IBinaryInteger<T>
        => storage.Subtract(T.One);

    /// <summary>
    /// Stores the bitwise AND and returns the previous value.
    /// </summary>
    /// <typeparam name="T">A supported unmanaged binary integer.</typeparam>
    /// <param name="storage">The original inline storage.</param>
    /// <param name="value">The bit mask.</param>
    /// <returns>The value before the update.</returns>
    public static T And<T>(this in PgAtomicValue<T> storage, T value) where T : unmanaged, IBinaryInteger<T>
    {
        ref T target = ref storage.GetReference();
        if (Unsafe.SizeOf<T>() == sizeof(int))
        {
            return Unsafe.BitCast<int, T>(Interlocked.And(ref Unsafe.As<T, int>(ref target), Unsafe.BitCast<T, int>(value)));
        }

        if (Unsafe.SizeOf<T>() == sizeof(long))
        {
            return Unsafe.BitCast<long, T>(Interlocked.And(ref Unsafe.As<T, long>(ref target), Unsafe.BitCast<T, long>(value)));
        }

        return Apply(ref target, value, static (current, operand) => current & operand, returnNew: false);
    }

    /// <summary>
    /// Stores the bitwise OR and returns the previous value.
    /// </summary>
    /// <typeparam name="T">A supported unmanaged binary integer.</typeparam>
    /// <param name="storage">The original inline storage.</param>
    /// <param name="value">The bit mask.</param>
    /// <returns>The value before the update.</returns>
    public static T Or<T>(this in PgAtomicValue<T> storage, T value) where T : unmanaged, IBinaryInteger<T>
    {
        ref T target = ref storage.GetReference();
        if (Unsafe.SizeOf<T>() == sizeof(int))
        {
            return Unsafe.BitCast<int, T>(Interlocked.Or(ref Unsafe.As<T, int>(ref target), Unsafe.BitCast<T, int>(value)));
        }

        if (Unsafe.SizeOf<T>() == sizeof(long))
        {
            return Unsafe.BitCast<long, T>(Interlocked.Or(ref Unsafe.As<T, long>(ref target), Unsafe.BitCast<T, long>(value)));
        }

        return Apply(ref target, value, static (current, operand) => current | operand, returnNew: false);
    }

    /// <summary>
    /// Stores the bitwise exclusive OR and returns the previous value.
    /// </summary>
    /// <typeparam name="T">A supported unmanaged binary integer.</typeparam>
    /// <param name="storage">The original inline storage.</param>
    /// <param name="value">The bit mask.</param>
    /// <returns>The value before the update.</returns>
    public static T Xor<T>(this in PgAtomicValue<T> storage, T value) where T : unmanaged, IBinaryInteger<T>
        => Apply(ref storage.GetReference(), value, static (current, operand) => current ^ operand, returnNew: false);

    /// <summary>
    /// Stores the larger of the current value and an operand and returns the previous value.
    /// </summary>
    /// <typeparam name="T">A supported unmanaged binary integer.</typeparam>
    /// <param name="storage">The original inline storage.</param>
    /// <param name="value">The other operand.</param>
    /// <returns>The value before the update.</returns>
    public static T Max<T>(this in PgAtomicValue<T> storage, T value) where T : unmanaged, IBinaryInteger<T>
        => Apply(ref storage.GetReference(), value, static (current, operand) => T.Max(current, operand), returnNew: false);

    /// <summary>
    /// Stores the smaller of the current value and an operand and returns the previous value.
    /// </summary>
    /// <typeparam name="T">A supported unmanaged binary integer.</typeparam>
    /// <param name="storage">The original inline storage.</param>
    /// <param name="value">The other operand.</param>
    /// <returns>The value before the update.</returns>
    public static T Min<T>(this in PgAtomicValue<T> storage, T value) where T : unmanaged, IBinaryInteger<T>
        => Apply(ref storage.GetReference(), value, static (current, operand) => T.Min(current, operand), returnNew: false);

    /// <summary>
    /// Stores the Boolean conjunction and returns the previous value.
    /// </summary>
    /// <param name="storage">The original inline storage.</param>
    /// <param name="value">The other operand.</param>
    /// <returns>The value before the update.</returns>
    public static bool And(this in PgAtomicValue<bool> storage, bool value)
        => Apply(ref storage.GetReference(), value, static (current, operand) => current & operand, returnNew: false);

    /// <summary>
    /// Stores the Boolean disjunction and returns the previous value.
    /// </summary>
    /// <param name="storage">The original inline storage.</param>
    /// <param name="value">The other operand.</param>
    /// <returns>The value before the update.</returns>
    public static bool Or(this in PgAtomicValue<bool> storage, bool value)
        => Apply(ref storage.GetReference(), value, static (current, operand) => current | operand, returnNew: false);

    /// <summary>
    /// Stores the Boolean exclusive OR and returns the previous value.
    /// </summary>
    /// <param name="storage">The original inline storage.</param>
    /// <param name="value">The other operand.</param>
    /// <returns>The value before the update.</returns>
    public static bool Xor(this in PgAtomicValue<bool> storage, bool value)
        => Apply(ref storage.GetReference(), value, static (current, operand) => current ^ operand, returnNew: false);

    private static T Apply<T>(ref T target, T value, Func<T, T, T> operation, bool returnNew) where T : unmanaged
    {
        // A stale first read only fails the exchange, which returns the current value for the next attempt.
        T current = NativeAtomicScalar.ReadAcquire(ref target);
        while (true)
        {
            T updated = operation(current, value);
            T observed = Interlocked.CompareExchange(ref target, updated, current);
            if (EqualityComparer<T>.Default.Equals(current, observed))
            {
                return returnNew ? updated : current;
            }

            current = observed;
        }
    }
}

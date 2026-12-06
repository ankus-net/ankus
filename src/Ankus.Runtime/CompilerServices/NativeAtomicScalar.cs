using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Ankus.CompilerServices;

/// <summary>
/// Validates the unmanaged primitive and enum types supported by scalar Interlocked operations, and reads and writes
/// them with the orderings those operations and <see cref="Volatile"/> give.
/// </summary>
internal static class NativeAtomicScalar
{
    /// <summary>
    /// Rejects unsupported types before their storage is accessed.
    /// </summary>
    /// <typeparam name="T">The requested unmanaged scalar.</typeparam>
    internal static void Validate<T>() where T : unmanaged
    {
        if ((!typeof(T).IsPrimitive && !typeof(T).IsEnum) || Unsafe.SizeOf<T>() is not (1 or 2 or 4 or 8))
        {
            throw new NotSupportedException($"The type '{typeof(T)}' is not supported by .NET scalar atomic operations.");
        }
    }

    /// <summary>
    /// Reads a validated scalar after a full barrier, ordered with other operations as an Interlocked operation is.
    /// </summary>
    /// <typeparam name="T">A validated scalar.</typeparam>
    /// <param name="location">The aligned storage.</param>
    /// <returns>The value read.</returns>
    /// <remarks>
    /// A compare-exchange that stores what it read orders the same way, but it takes the storage's cache line for
    /// writing, which every other process reading the value then has to fetch again.
    /// </remarks>
    internal static T Read<T>(ref T location) where T : unmanaged
    {
        Interlocked.MemoryBarrier();
        return ReadAcquire(ref location);
    }

    /// <summary>
    /// Reads a validated scalar with acquire ordering: no later read or write moves before it.
    /// </summary>
    /// <typeparam name="T">A validated scalar.</typeparam>
    /// <param name="location">The aligned storage.</param>
    /// <returns>The value read.</returns>
    internal static T ReadAcquire<T>(ref T location) where T : unmanaged
    {
        if (Unsafe.SizeOf<T>() == sizeof(byte))
        {
            return Unsafe.BitCast<byte, T>(Volatile.Read(ref Unsafe.As<T, byte>(ref location)));
        }

        if (Unsafe.SizeOf<T>() == sizeof(ushort))
        {
            return Unsafe.BitCast<ushort, T>(Volatile.Read(ref Unsafe.As<T, ushort>(ref location)));
        }

        if (Unsafe.SizeOf<T>() == sizeof(uint))
        {
            return Unsafe.BitCast<uint, T>(Volatile.Read(ref Unsafe.As<T, uint>(ref location)));
        }

        return Unsafe.BitCast<ulong, T>(Volatile.Read(ref Unsafe.As<T, ulong>(ref location)));
    }

    /// <summary>
    /// Writes a validated scalar with release ordering: no earlier read or write moves after it.
    /// </summary>
    /// <typeparam name="T">A validated scalar.</typeparam>
    /// <param name="location">The aligned storage.</param>
    /// <param name="value">The value to store.</param>
    internal static void WriteRelease<T>(ref T location, T value) where T : unmanaged
    {
        if (Unsafe.SizeOf<T>() == sizeof(byte))
        {
            Volatile.Write(ref Unsafe.As<T, byte>(ref location), Unsafe.BitCast<T, byte>(value));
        }
        else if (Unsafe.SizeOf<T>() == sizeof(ushort))
        {
            Volatile.Write(ref Unsafe.As<T, ushort>(ref location), Unsafe.BitCast<T, ushort>(value));
        }
        else if (Unsafe.SizeOf<T>() == sizeof(uint))
        {
            Volatile.Write(ref Unsafe.As<T, uint>(ref location), Unsafe.BitCast<T, uint>(value));
        }
        else
        {
            Volatile.Write(ref Unsafe.As<T, ulong>(ref location), Unsafe.BitCast<T, ulong>(value));
        }
    }
}

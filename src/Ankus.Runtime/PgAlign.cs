using System;
using System.Numerics;

namespace Ankus;

/// <summary>
/// PostgreSQL's alignment macros from <c>c.h</c>, such as <c>MAXALIGN</c>, for sizes and offsets of structures PostgreSQL
/// lays out, as pgrx's <c>pg_sys::align</c> functions provide them.
/// </summary>
/// <remarks>
/// The constants are the <c>ALIGNOF_*</c> values every supported platform's PostgreSQL defines; each is a power of two.
/// </remarks>
public static class PgAlign
{
    /// <summary>
    /// The alignment of C <c>short</c>, <c>ALIGNOF_SHORT</c>.
    /// </summary>
    public const int ShortAlignment = 2;

    /// <summary>
    /// The alignment of C <c>int</c>, <c>ALIGNOF_INT</c>.
    /// </summary>
    public const int IntAlignment = 4;

    /// <summary>
    /// The alignment of C <c>double</c>, <c>ALIGNOF_DOUBLE</c>.
    /// </summary>
    public const int DoubleAlignment = 8;

    /// <summary>
    /// The alignment PostgreSQL gives every palloc'd chunk and on-disk tuple, <c>MAXIMUM_ALIGNOF</c>.
    /// </summary>
    public const int MaximumAlignment = 8;

    /// <summary>
    /// The alignment of shared buffers, <c>ALIGNOF_BUFFER</c>.
    /// </summary>
    public const int BufferAlignment = 32;

    /// <summary>
    /// Rounds a length up to a multiple of an alignment, as <c>TYPEALIGN(alignval, len)</c> does.
    /// </summary>
    /// <param name="alignment">The alignment, a power of two.</param>
    /// <param name="length">The length to round.</param>
    /// <returns>The smallest multiple of the alignment that is at least the length.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The alignment isn't a power of two.</exception>
    /// <exception cref="OverflowException">The result doesn't fit.</exception>
    public static nuint TypeAlign(nuint alignment, nuint length)
    {
        RequirePowerOfTwo(alignment);
        return checked(length + (alignment - 1)) & ~(alignment - 1);
    }

    /// <summary>
    /// Rounds a length down to a multiple of an alignment, as <c>TYPEALIGN_DOWN(alignval, len)</c> does.
    /// </summary>
    /// <param name="alignment">The alignment, a power of two.</param>
    /// <param name="length">The length to round.</param>
    /// <returns>The largest multiple of the alignment that is at most the length.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The alignment isn't a power of two.</exception>
    public static nuint TypeAlignDown(nuint alignment, nuint length)
    {
        RequirePowerOfTwo(alignment);
        return length & ~(alignment - 1);
    }

    /// <summary>
    /// Rounds a length up to the alignment of C <c>short</c>, as <c>SHORTALIGN</c> does.
    /// </summary>
    /// <param name="length">The length to round.</param>
    /// <returns>The aligned length.</returns>
    public static nuint ShortAlign(nuint length) => TypeAlign(ShortAlignment, length);

    /// <summary>
    /// Rounds a length up to the alignment of C <c>int</c>, as <c>INTALIGN</c> does.
    /// </summary>
    /// <param name="length">The length to round.</param>
    /// <returns>The aligned length.</returns>
    public static nuint IntAlign(nuint length) => TypeAlign(IntAlignment, length);

    /// <summary>
    /// Rounds a length up to the alignment of C <c>double</c>, as <c>DOUBLEALIGN</c> does.
    /// </summary>
    /// <param name="length">The length to round.</param>
    /// <returns>The aligned length.</returns>
    public static nuint DoubleAlign(nuint length) => TypeAlign(DoubleAlignment, length);

    /// <summary>
    /// Rounds a length up to <see cref="MaximumAlignment"/>, as <c>MAXALIGN</c> does.
    /// </summary>
    /// <param name="length">The length to round.</param>
    /// <returns>The aligned length.</returns>
    public static nuint MaxAlign(nuint length) => TypeAlign(MaximumAlignment, length);

    /// <summary>
    /// Rounds a length down to a multiple of <see cref="MaximumAlignment"/>, as <c>MAXALIGN_DOWN</c> does.
    /// </summary>
    /// <param name="length">The length to round.</param>
    /// <returns>The aligned length.</returns>
    public static nuint MaxAlignDown(nuint length) => TypeAlignDown(MaximumAlignment, length);

    /// <summary>
    /// Rounds a length up to <see cref="BufferAlignment"/>, as <c>BUFFERALIGN</c> does.
    /// </summary>
    /// <param name="length">The length to round.</param>
    /// <returns>The aligned length.</returns>
    public static nuint BufferAlign(nuint length) => TypeAlign(BufferAlignment, length);

    private static void RequirePowerOfTwo(nuint alignment)
    {
        if (!BitOperations.IsPow2(alignment))
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), alignment, "The alignment must be a power of two.");
        }
    }
}

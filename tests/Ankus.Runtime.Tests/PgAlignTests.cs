namespace Ankus.Runtime.Tests;

/// <summary>
/// Checks PgAlign's rounding against pgrx 0.20.1's <c>pg_sys::align</c> unit tests.
/// </summary>
[TestClass]
public sealed class PgAlignTests
{
    /// <summary>
    /// Lengths round up and down to the alignment, as pgrx's <c>round_to_the_alignment</c> checks.
    /// </summary>
    [TestMethod]
    public void RoundsToTheAlignment()
    {
        Assert.AreEqual((nuint)0, PgAlign.TypeAlign(8, 0));
        Assert.AreEqual((nuint)8, PgAlign.TypeAlign(8, 1));
        Assert.AreEqual((nuint)8, PgAlign.TypeAlign(8, 8));
        Assert.AreEqual((nuint)16, PgAlign.TypeAlign(8, 9));
        Assert.AreEqual((nuint)8, PgAlign.TypeAlignDown(8, 15));
        Assert.AreEqual((nuint)PgAlign.MaximumAlignment, PgAlign.MaxAlign(1));
        Assert.AreEqual((nuint)PgAlign.MaximumAlignment, PgAlign.MaxAlignDown(PgAlign.MaximumAlignment + 1));
        Assert.AreEqual((nuint)PgAlign.BufferAlignment, PgAlign.BufferAlign(1));
    }

    /// <summary>
    /// An alignment that isn't a power of two is rejected, where PostgreSQL's formula would give a wrong answer, and a
    /// rounding that doesn't fit throws.
    /// </summary>
    [TestMethod]
    public void RejectsAlignmentsThatArentPowersOfTwo()
    {
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PgAlign.TypeAlign(12, 5));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PgAlign.TypeAlignDown(0, 5));
        Assert.ThrowsExactly<OverflowException>(() => PgAlign.MaxAlign(nuint.MaxValue));
    }
}

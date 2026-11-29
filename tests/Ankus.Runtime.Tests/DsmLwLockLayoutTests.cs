using System.Runtime.CompilerServices;

namespace Ankus.Runtime.Tests;

/// <summary>
/// Checks the layout native code relies on: PostgreSQL's lock in the first 56 bytes, the tranche at byte 56, and the
/// value at byte 64.
/// </summary>
[TestClass]
public sealed class DsmLwLockLayoutTests
{
    /// <summary>
    /// The value follows the 64-byte lock storage for values of every alignment up to 16.
    /// </summary>
    [TestMethod]
    public void ValuesFollowTheLockStorage()
    {
        Assert.AreEqual(72, Unsafe.SizeOf<PgDsmLwLock<byte>>());
        Assert.AreEqual(72, Unsafe.SizeOf<PgDsmLwLock<long>>());
        Assert.AreEqual(80, Unsafe.SizeOf<PgDsmLwLock<Int128>>());
    }

    /// <summary>
    /// A tranche rejects names PostgreSQL can't hold.
    /// </summary>
    [TestMethod]
    public void TrancheNamesAreChecked()
    {
        Assert.ThrowsExactly<ArgumentException>(() => new PgDsmLwLockTranche(""));
        Assert.ThrowsExactly<ArgumentException>(() => new PgDsmLwLockTranche("a\0b"));
        Assert.AreEqual("scan", new PgDsmLwLockTranche("scan").Name);
    }
}

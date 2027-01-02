using System.Runtime.InteropServices;

namespace Ankus.Runtime.Tests;

/// <summary>
/// Verifies bind parameter values, the parameter block the native command reads and timeout conversion for
/// replication connections.
/// </summary>
[TestClass]
public sealed class PgReplicationParameterTests
{
    /// <summary>
    /// Text and binary factories keep their format, type and value, and SQL NULL comes from a null value or the default.
    /// </summary>
    [TestMethod]
    public void FactoriesKeepFormatTypeAndNull()
    {
        PgReplicationParameter text = PgReplicationParameter.Text("café", (uint)PgBuiltInOid.TextOid);
        Assert.IsFalse(text.IsBinary);
        Assert.IsFalse(text.IsNull);
        Assert.AreEqual((uint)PgBuiltInOid.TextOid, text.TypeOid);
        Assert.AreEqual("café", text.TextValue);

        PgReplicationParameter bytes = PgReplicationParameter.Binary(new byte[] { 0, 1, 2 }.AsMemory(1), (uint)PgBuiltInOid.ByteaOid);
        Assert.IsTrue(bytes.IsBinary);
        Assert.IsFalse(bytes.IsNull);
        Assert.AreSequenceEqual(new byte[] { 1, 2 }.AsEnumerable(), bytes.BinaryValue.ToArray());

        PgReplicationParameter empty = PgReplicationParameter.Binary([], (uint)PgBuiltInOid.ByteaOid);
        Assert.IsFalse(empty.IsNull);
        Assert.IsTrue(PgReplicationParameter.Text(null).IsNull);
        Assert.IsTrue(PgReplicationParameter.Binary(null, (uint)PgBuiltInOid.ByteaOid).IsNull);
        Assert.IsTrue(PgReplicationParameter.Binary(null, (uint)PgBuiltInOid.ByteaOid).IsBinary);
        PgReplicationParameter unspecified = default;
        Assert.IsTrue(unspecified.IsNull);
        Assert.IsFalse(unspecified.IsBinary);
        Assert.AreEqual(0u, unspecified.TypeOid);
    }

    /// <summary>
    /// The block holds the count and result format, then each parameter's type, format and length, -1 for SQL NULL,
    /// and its bytes; text is UTF-8 followed by a zero byte that its length leaves out.
    /// </summary>
    [TestMethod]
    public void ParameterBlocksHoldEachValue()
    {
        Assert.IsNull(PgReplicationConnection.Parameters([], binary: false));
        Assert.AreSequenceEqual(Words(0, 1), PgReplicationConnection.Parameters([], binary: true)!);

        byte[] block = PgReplicationConnection.Parameters(
            [PgReplicationParameter.Text("é", 25), PgReplicationParameter.Binary([0xff, 0], 17), default], binary: false)!;
        byte[] expected =
        [
            .. Words(3, 0),
            .. Words(25, 0, 2), 0xc3, 0xa9, 0,
            .. Words(17, 1, 2), 0xff, 0,
            .. Words(0, 0, -1),
        ];
        Assert.AreSequenceEqual(expected, block);
    }

    /// <summary>
    /// Text with a zero character and more parameters than the protocol carries are refused before anything is sent.
    /// </summary>
    [TestMethod]
    public void ParameterBlocksRefuseWhatTheProtocolCannotCarry()
    {
        Assert.ThrowsExactly<ArgumentException>(static () => PgReplicationConnection.Parameters([PgReplicationParameter.Text("a\0b")], binary: false));
        PgReplicationParameter[] many = new PgReplicationParameter[65536];
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => PgReplicationConnection.Parameters(many, binary: false));
        Assert.HasCount(8 + (65535 * 12), PgReplicationConnection.Parameters(many.AsSpan(1), binary: false)!);
    }

    /// <summary>
    /// A timeout rounds up to whole milliseconds, an infinite one becomes -1, and zero, negative and longer timeouts
    /// are refused.
    /// </summary>
    [TestMethod]
    public void TimeoutsRoundUpToMilliseconds()
    {
        Assert.AreEqual(-1, PgReplicationConnection.Milliseconds(Timeout.InfiniteTimeSpan, "timeout"));
        Assert.AreEqual(1, PgReplicationConnection.Milliseconds(TimeSpan.FromTicks(1), "timeout"));
        Assert.AreEqual(1500, PgReplicationConnection.Milliseconds(TimeSpan.FromMilliseconds(1500), "timeout"));
        Assert.AreEqual(int.MaxValue, PgReplicationConnection.Milliseconds(TimeSpan.FromMilliseconds(int.MaxValue), "timeout"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(static () => PgReplicationConnection.Milliseconds(TimeSpan.Zero, "timeout"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(static () => PgReplicationConnection.Milliseconds(TimeSpan.FromMilliseconds(-2), "timeout"));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(static () =>
            PgReplicationConnection.Milliseconds(TimeSpan.FromMilliseconds(int.MaxValue + 1.0), "timeout"));
    }

    private static byte[] Words(params int[] values) => MemoryMarshal.AsBytes(values.AsSpan()).ToArray();
}

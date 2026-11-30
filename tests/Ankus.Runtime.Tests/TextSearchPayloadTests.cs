using System.Buffers.Binary;
using System.Text;

namespace Ankus.Runtime.Tests;

/// <summary>
/// Checks the decoding of the lexemes and query items that the native text search helpers send.
/// </summary>
[TestClass]
public sealed class TextSearchPayloadTests
{
    /// <summary>
    /// Lexemes keep their UTF-8 text, and each position its 14-bit position and 2-bit label.
    /// </summary>
    [TestMethod]
    public void LexemesDecodePositionsAndLabels()
    {
        byte[] payload = [.. Int32(2), .. Text("a"), .. UInt16(2), .. UInt16(1), .. UInt16(0x8003), .. Text("日本"), .. UInt16(0)];
        PgTsLexeme[] lexemes = TextSearchPayload.Lexemes(payload);
        Assert.HasCount(2, lexemes);
        Assert.AreEqual("a", lexemes[0].Text);
        Assert.AreSequenceEqual([new PgTsPosition(1, PgTsWeight.D), new PgTsPosition(3, PgTsWeight.B)], lexemes[0].Positions);
        Assert.AreEqual("日本", lexemes[1].Text);
        Assert.IsEmpty(lexemes[1].Positions);
    }

    /// <summary>
    /// Items decode operands with their labels and prefix flags, and operators with a phrase's distance.
    /// </summary>
    [TestMethod]
    public void ItemsDecodeOperandsAndOperators()
    {
        byte[] payload = [.. Int32(3), 2, 4, .. UInt16(2), 1, 12, 1, .. Text("b"), 1, 0, 0, .. Text("a")];
        PgTsQueryItem[] items = TextSearchPayload.Items(payload);
        Assert.HasCount(3, items);
        Assert.AreEqual(PgTsOperator.Phrase, items[0].Operator);
        Assert.AreEqual((ushort)2, items[0].Distance);
        Assert.IsFalse(items[0].IsOperand);
        Assert.AreEqual("b", items[1].Operand);
        Assert.AreEqual(PgTsWeights.A | PgTsWeights.B, items[1].Weights);
        Assert.IsTrue(items[1].IsPrefix);
        Assert.AreEqual("a", items[2].Operand);
        Assert.AreEqual(PgTsWeights.None, items[2].Weights);
        Assert.IsFalse(items[2].IsPrefix);
    }

    /// <summary>
    /// A truncated, oversized, trailing or invalid payload is rejected instead of read past its end.
    /// </summary>
    /// <param name="hex">The payload in hexadecimal.</param>
    [TestMethod]
    [DataRow("00000001")]
    [DataRow("00000001000000056100")]
    [DataRow("7fffffff")]
    [DataRow("0000000000")]
    [DataRow("0000000100000001ff0000")]
    public void MalformedLexemesAreRejected(string hex)
        => Assert.ThrowsExactly<InvalidOperationException>(() => TextSearchPayload.Lexemes(Convert.FromHexString(hex)));

    /// <summary>
    /// An item of an unknown kind is rejected.
    /// </summary>
    [TestMethod]
    public void UnknownItemsAreRejected()
        => Assert.ThrowsExactly<InvalidOperationException>(() => TextSearchPayload.Items([.. Int32(1), 3]));

    /// <summary>
    /// The default values are the empty tsvector and tsquery, and equal values hash alike without a backend.
    /// </summary>
    [TestMethod]
    public void DefaultsAreEmpty()
    {
        Assert.AreEqual(default, new PgTsVector(new byte[4]));
        Assert.AreEqual(default(PgTsVector).GetHashCode(), new PgTsVector(new byte[4]).GetHashCode());
        Assert.AreEqual(default, new PgTsQuery(new byte[4]));
        Assert.AreNotEqual(default, new PgTsVector([1, 0, 0, 0, 2, 0, 0, 0]));
    }

    private static byte[] Int32(int value)
    {
        byte[] bytes = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] UInt16(ushort value)
    {
        byte[] bytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Text(string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        return [.. Int32(bytes.Length), .. bytes];
    }
}

using System;
using System.Buffers.Binary;
using System.Text;

namespace Ankus;

/// <summary>
/// Decodes the lexemes and query items the native text search helpers send: network byte order integers and UTF-8 text,
/// read from the selected headers' layout in native code.
/// </summary>
internal static class TextSearchPayload
{
    private static readonly UTF8Encoding s_strict = new(false, true);

    /// <summary>
    /// Decodes a tsvector's lexemes, each with its positions.
    /// </summary>
    /// <param name="payload">The native helper's output.</param>
    /// <returns>The lexemes in stored order.</returns>
    internal static PgTsLexeme[] Lexemes(ReadOnlySpan<byte> payload)
    {
        int offset = 0;
        var lexemes = new PgTsLexeme[Count(payload, ref offset)];
        for (int index = 0; index < lexemes.Length; index++)
        {
            string text = Text(payload, ref offset);
            var positions = new PgTsPosition[ReadUInt16(payload, ref offset)];
            for (int position = 0; position < positions.Length; position++)
            {
                ushort value = ReadUInt16(payload, ref offset);
                positions[position] = new PgTsPosition((ushort)(value & 0x3FFF), (PgTsWeight)(value >> 14));
            }

            lexemes[index] = new PgTsLexeme(text, positions);
        }

        return End(payload, offset, lexemes);
    }

    /// <summary>
    /// Decodes a tsquery's items.
    /// </summary>
    /// <param name="payload">The native helper's output.</param>
    /// <returns>The items in stored prefix order.</returns>
    internal static PgTsQueryItem[] Items(ReadOnlySpan<byte> payload)
    {
        int offset = 0;
        var items = new PgTsQueryItem[Count(payload, ref offset)];
        for (int index = 0; index < items.Length; index++)
        {
            switch (ReadByte(payload, ref offset))
            {
                // QI_VAL.
                case 1:
                    var weights = (PgTsWeights)ReadByte(payload, ref offset);
                    bool prefix = ReadByte(payload, ref offset) != 0;
                    items[index] = new PgTsQueryItem(Text(payload, ref offset), weights, prefix);
                    break;

                // QI_OPR.
                case 2:
                    var @operator = (PgTsOperator)ReadByte(payload, ref offset);
                    items[index] = new PgTsQueryItem(@operator, ReadUInt16(payload, ref offset));
                    break;

                default:
                    throw Invalid();
            }
        }

        return End(payload, offset, items);
    }

    private static int Count(ReadOnlySpan<byte> payload, ref int offset)
    {
        int count = ReadInt32(payload, ref offset);
        return count >= 0 && count <= payload.Length ? count : throw Invalid();
    }

    private static string Text(ReadOnlySpan<byte> payload, ref int offset)
    {
        int length = ReadInt32(payload, ref offset);
        if (length < 0 || length > payload.Length - offset)
        {
            throw Invalid();
        }

        string text;
        try
        {
            text = s_strict.GetString(payload.Slice(offset, length));
        }
        catch (DecoderFallbackException error)
        {
            throw new InvalidOperationException("The native text search helper returned text that isn't UTF-8.", error);
        }

        offset += length;
        return text;
    }

    private static byte ReadByte(ReadOnlySpan<byte> payload, ref int offset)
        => offset < payload.Length ? payload[offset++] : throw Invalid();

    private static ushort ReadUInt16(ReadOnlySpan<byte> payload, ref int offset)
    {
        ushort value = payload.Length - offset >= 2 ? BinaryPrimitives.ReadUInt16BigEndian(payload[offset..]) : throw Invalid();
        offset += 2;
        return value;
    }

    private static int ReadInt32(ReadOnlySpan<byte> payload, ref int offset)
    {
        int value = payload.Length - offset >= 4 ? BinaryPrimitives.ReadInt32BigEndian(payload[offset..]) : throw Invalid();
        offset += 4;
        return value;
    }

    private static T[] End<T>(ReadOnlySpan<byte> payload, int offset, T[] values) => offset == payload.Length ? values : throw Invalid();

    private static InvalidOperationException Invalid() => new("The native text search helper returned a malformed payload.");
}

using System;
using System.Buffers;

namespace Ankus;

/// <summary>
/// Carries a tsvector as its stored bytes, as a generated base type's codec carries its payload.
/// </summary>
internal sealed class PgTsVectorCodec : PgTypeCodec<PgTsVector>
{
    /// <inheritdoc />
    public override PgTsVector Read(ReadOnlySpan<byte> payload) => new(payload.ToArray());

    /// <inheritdoc />
    public override void Write(PgTsVector value, IBufferWriter<byte> destination) => destination.Write(value.Payload);

    /// <inheritdoc />
    public override PgTsVector Parse(string text) => PgTsVector.Parse(text);

    /// <inheritdoc />
    public override string Format(PgTsVector value) => value.ToString();
}

/// <summary>
/// Carries a tsquery as its stored bytes, as a generated base type's codec carries its payload.
/// </summary>
internal sealed class PgTsQueryCodec : PgTypeCodec<PgTsQuery>
{
    /// <inheritdoc />
    public override PgTsQuery Read(ReadOnlySpan<byte> payload) => new(payload.ToArray());

    /// <inheritdoc />
    public override void Write(PgTsQuery value, IBufferWriter<byte> destination) => destination.Write(value.Payload);

    /// <inheritdoc />
    public override PgTsQuery Parse(string text) => PgTsQuery.Parse(text);

    /// <inheritdoc />
    public override string Format(PgTsQuery value) => value.ToString();
}

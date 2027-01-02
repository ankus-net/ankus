using System;

namespace Ankus;

/// <summary>
/// Describes a bind parameter for a command on a <see cref="PgReplicationConnection"/>: a value in PostgreSQL's text
/// or binary format, or SQL NULL, with the type the server reads it as.
/// </summary>
/// <remarks>
/// A type OID of zero lets the server infer the parameter's type from the command, as an untyped literal would. A binary
/// value must be in the type's binary format, such as a <c>bytea</c> value's bytes. The default value is a text SQL NULL
/// of unspecified type.
/// </remarks>
public readonly struct PgReplicationParameter
{
    private readonly bool _hasBinaryValue;

    private PgReplicationParameter(uint typeOid, string? text, ReadOnlyMemory<byte> binary, bool isBinary, bool hasBinaryValue)
    {
        TypeOid = typeOid;
        TextValue = text;
        BinaryValue = binary;
        IsBinary = isBinary;
        _hasBinaryValue = hasBinaryValue;
    }

    /// <summary>
    /// Gets the PostgreSQL type OID the server reads the value as, or zero to let the server infer it.
    /// </summary>
    public uint TypeOid { get; }

    /// <summary>
    /// Gets whether the value is in the type's binary format.
    /// </summary>
    public bool IsBinary { get; }

    /// <summary>
    /// Gets whether the value is SQL NULL.
    /// </summary>
    public bool IsNull => IsBinary ? !_hasBinaryValue : TextValue is null;

    /// <summary>
    /// Gets a text parameter's value, or null for SQL NULL and binary parameters.
    /// </summary>
    internal string? TextValue { get; }

    /// <summary>
    /// Gets a binary parameter's value.
    /// </summary>
    internal ReadOnlyMemory<byte> BinaryValue { get; }

    /// <summary>
    /// Creates a parameter in text format, as the type's input function reads it.
    /// </summary>
    /// <param name="value">The value's text, or null for SQL NULL.</param>
    /// <param name="typeOid">The parameter's type OID, or zero to let the server infer it.</param>
    /// <returns>The parameter.</returns>
    public static PgReplicationParameter Text(string? value, uint typeOid = 0)
        => new(typeOid, value, default, isBinary: false, hasBinaryValue: false);

    /// <summary>
    /// Creates a parameter in binary format, as the type's receive function reads it.
    /// </summary>
    /// <param name="value">The value's bytes, or null for SQL NULL.</param>
    /// <param name="typeOid">The parameter's type OID, such as <see cref="PgBuiltInOid.ByteaOid"/> for bytes the server
    /// stores as they are.</param>
    /// <returns>The parameter.</returns>
    public static PgReplicationParameter Binary(byte[]? value, uint typeOid)
        => new(typeOid, null, value, isBinary: true, hasBinaryValue: value is not null);

    /// <summary>
    /// Creates a parameter in binary format from part of a buffer, as the type's receive function reads it.
    /// </summary>
    /// <param name="value">The value's bytes.</param>
    /// <param name="typeOid">The parameter's type OID, such as <see cref="PgBuiltInOid.ByteaOid"/> for bytes the server
    /// stores as they are.</param>
    /// <returns>The parameter.</returns>
    public static PgReplicationParameter Binary(ReadOnlyMemory<byte> value, uint typeOid)
        => new(typeOid, null, value, isBinary: true, hasBinaryValue: true);
}

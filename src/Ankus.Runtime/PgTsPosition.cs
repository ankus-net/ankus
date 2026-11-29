namespace Ankus;

/// <summary>
/// Holds one position of a tsvector lexeme and its label.
/// </summary>
/// <param name="Position">The word's position in the document, from 1 to 16383.</param>
/// <param name="Weight">The position's label.</param>
public readonly record struct PgTsPosition(ushort Position, PgTsWeight Weight);

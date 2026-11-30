using System.Collections.Generic;

namespace Ankus;

/// <summary>
/// Holds one lexeme of a tsvector, in stored order, with its positions.
/// </summary>
public sealed class PgTsLexeme
{
    internal PgTsLexeme(string text, PgTsPosition[] positions)
    {
        Text = text;
        Positions = positions;
    }

    /// <summary>
    /// Gets the normalized word.
    /// </summary>
    public string Text { get; }

    /// <summary>
    /// Gets the word's positions in ascending order, or none for a tsvector that PostgreSQL stored without them, as
    /// <c>strip</c> does.
    /// </summary>
    public IReadOnlyList<PgTsPosition> Positions { get; }

    /// <summary>
    /// Returns the word.
    /// </summary>
    /// <returns>The word.</returns>
    public override string ToString() => Text;
}

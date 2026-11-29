namespace Ankus;

/// <summary>
/// Labels a lexeme position in a tsvector, as PostgreSQL's <c>setweight</c> assigns it. An unlabeled position is
/// <see cref="D"/>.
/// </summary>
public enum PgTsWeight : byte
{
    /// <summary>
    /// The lowest label, which PostgreSQL leaves out of a tsvector's text.
    /// </summary>
    D = 0,

    /// <summary>
    /// The third label.
    /// </summary>
    C = 1,

    /// <summary>
    /// The second label.
    /// </summary>
    B = 2,

    /// <summary>
    /// The highest label.
    /// </summary>
    A = 3,
}

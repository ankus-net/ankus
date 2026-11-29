namespace Ankus;

/// <summary>
/// Represents PostgreSQL's 32-bit multixact ID, which names a set of transactions that lock one row together.
/// </summary>
/// <param name="Value">The raw multixact ID.</param>
public readonly record struct PgMultiXactId(uint Value)
{
    /// <summary>
    /// Gets PostgreSQL's invalid multixact ID, <c>InvalidMultiXactId</c>.
    /// </summary>
    public static PgMultiXactId Invalid => new(0);

    /// <summary>
    /// Gets the first multixact ID, <c>FirstMultiXactId</c>.
    /// </summary>
    public static PgMultiXactId First => new(1);

    /// <summary>
    /// Gets the largest multixact ID, <c>MaxMultiXactId</c>.
    /// </summary>
    public static PgMultiXactId Max => new(uint.MaxValue);

    /// <summary>
    /// Gets whether the multixact ID is valid.
    /// </summary>
    public bool IsValid => Value != Invalid.Value;
}

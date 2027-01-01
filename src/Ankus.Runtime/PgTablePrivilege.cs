namespace Ankus;

/// <summary>
/// Selects a privilege on a table or another relation, as <c>has_table_privilege</c> names them.
/// </summary>
public enum PgTablePrivilege
{
    /// <summary>
    /// Reads rows, and for a sequence, its value.
    /// </summary>
    Select,

    /// <summary>
    /// Inserts rows.
    /// </summary>
    Insert,

    /// <summary>
    /// Updates rows, and for a sequence, sets its value.
    /// </summary>
    Update,

    /// <summary>
    /// Deletes rows.
    /// </summary>
    Delete,

    /// <summary>
    /// Empties the table with <c>TRUNCATE</c>.
    /// </summary>
    Truncate,

    /// <summary>
    /// Creates a foreign key that references the table.
    /// </summary>
    References,

    /// <summary>
    /// Creates a trigger on the table.
    /// </summary>
    Trigger,

    /// <summary>
    /// Runs maintenance commands such as <c>VACUUM</c>, <c>ANALYZE</c> and <c>REINDEX</c>. PostgreSQL 17 added it.
    /// </summary>
    Maintain,
}

namespace Ankus;

/// <summary>
/// Selects a privilege on a column, as <c>has_column_privilege</c> names them.
/// </summary>
public enum PgColumnPrivilege
{
    /// <summary>
    /// Reads the column.
    /// </summary>
    Select,

    /// <summary>
    /// Gives the column a value in an inserted row.
    /// </summary>
    Insert,

    /// <summary>
    /// Changes the column in an updated row.
    /// </summary>
    Update,

    /// <summary>
    /// Uses the column in a foreign key that references the table.
    /// </summary>
    References,
}

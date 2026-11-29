#if !ANKUS_PG13 && !ANKUS_PG14
using Ankus.Postgres;
#endif

namespace Ankus.TestExtension;

/// <summary>
/// Calls PostgreSQL's backend timeout API, which the header manifests for PostgreSQL 15 through 19 include, as pgrx 0.20's
/// do. PostgreSQL 13 and 14 keep pgrx 0.19.3's manifests, which leave it out.
/// </summary>
public static class TimeoutFunctions
{
#if !ANKUS_PG13 && !ANKUS_PG14
    /// <summary>
    /// Reports whether PostgreSQL has armed the statement timeout for the running statement.
    /// </summary>
    /// <returns>Whether <c>STATEMENT_TIMEOUT</c> is active.</returns>
    [PgFunction]
    public static bool StatementTimeoutActive()
    {
        // The call only reads the backend's timeout table.
        unsafe
        {
            return NativeMethods.get_timeout_active(TimeoutId.STATEMENT_TIMEOUT);
        }
    }
#endif
}

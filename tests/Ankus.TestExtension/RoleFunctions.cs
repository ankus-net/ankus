using System.Diagnostics;
using System.Globalization;

namespace Ankus.TestExtension;

/// <summary>
/// Finds roles and checks their membership and privileges through <see cref="PgRole"/>, so the integration tests can
/// compare each answer with PostgreSQL's own SQL functions.
/// </summary>
[PgSchema("role_check")]
public static class RoleFunctions
{
    private static string? s_commitCheck;

    /// <summary>
    /// Finds a role by its exact name.
    /// </summary>
    /// <param name="name">The role's name.</param>
    /// <returns>The role's OID, or null when no role has the name.</returns>
    [PgFunction]
    public static uint? Find(string name) => PgRole.Find(name)?.Oid;

    /// <summary>
    /// Finds a role by its OID.
    /// </summary>
    /// <param name="oid">The role's OID.</param>
    /// <returns>The OID, or null when no role has it.</returns>
    [PgFunction]
    public static uint? FindOid(uint oid) => PgRole.Find(oid)?.Oid;

    /// <summary>
    /// Describes a role.
    /// </summary>
    /// <param name="role">The role's OID.</param>
    /// <returns>The role's name and whether it is a superuser.</returns>
    [PgFunction]
    public static string Describe(uint role)
    {
        PgRole found = new(role);
        return found.Name + "|" + found.IsSuperuser.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Names the session user and the current user.
    /// </summary>
    /// <returns>Both names.</returns>
    [PgFunction]
    public static string Users() => PgRole.SessionUser.Name + "|" + PgRole.CurrentUser.Name;

    /// <summary>
    /// Names the session user and the current user inside a <c>SECURITY DEFINER</c> function, checks each one's
    /// <c>INSERT</c> privilege on a table, and tries <c>SET ROLE</c>, which PostgreSQL refuses there.
    /// </summary>
    /// <param name="table">The table's OID.</param>
    /// <returns>The names, the two privileges, the SQLSTATE of <c>SET ROLE</c>, and whether both users stayed the same.</returns>
    [PgFunction(SecurityDefiner = true)]
    public static string DefinerUsers(uint table)
    {
        PgRole session = PgRole.SessionUser;
        PgRole current = PgRole.CurrentUser;
        string setRole = "set";
        try
        {
            _ = Spi.Execute("SET ROLE NONE");
        }
        catch (PgException error)
        {
            setRole = error.SqlState;
        }

        return string.Join('|', session.Name, current.Name,
            session.HasTablePrivilege(table, PgTablePrivilege.Insert).ToString(CultureInfo.InvariantCulture),
            current.HasTablePrivilege(table, PgTablePrivilege.Insert).ToString(CultureInfo.InvariantCulture), setRole,
            (PgRole.SessionUser == session && PgRole.CurrentUser == current).ToString(CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// Checks membership.
    /// </summary>
    /// <param name="member">The member's OID.</param>
    /// <param name="role">The role's OID.</param>
    /// <returns>Whether the member is a member of the role.</returns>
    [PgFunction]
    public static bool IsMember(uint member, uint role) => new PgRole(member).IsMemberOf(new PgRole(role));

    /// <summary>
    /// Checks having another role's privileges.
    /// </summary>
    /// <param name="member">The member's OID.</param>
    /// <param name="role">The role's OID.</param>
    /// <returns>Whether the member has the role's privileges.</returns>
    [PgFunction]
    public static bool HasPrivilegesOf(uint member, uint role) => new PgRole(member).HasPrivilegesOf(new PgRole(role));

    /// <summary>
    /// Checks being able to set another role.
    /// </summary>
    /// <param name="member">The member's OID.</param>
    /// <param name="role">The role's OID.</param>
    /// <returns>Whether the member may set the role.</returns>
    [PgFunction]
    public static bool CanSetRole(uint member, uint role) => new PgRole(member).CanSetRole(new PgRole(role));

    /// <summary>
    /// Checks a table privilege.
    /// </summary>
    /// <param name="role">The role's OID.</param>
    /// <param name="table">The table's OID.</param>
    /// <param name="privilege">The privilege's SQL keyword.</param>
    /// <returns>Whether the role holds the privilege.</returns>
    [PgFunction]
    public static bool TablePrivilege(uint role, uint table, string privilege)
        => new PgRole(role).HasTablePrivilege(table, ParseTable(privilege));

    /// <summary>
    /// Checks a column privilege by column name.
    /// </summary>
    /// <param name="role">The role's OID.</param>
    /// <param name="table">The table's OID.</param>
    /// <param name="column">The column's name.</param>
    /// <param name="privilege">The privilege's SQL keyword.</param>
    /// <returns>Whether the role holds the privilege.</returns>
    [PgFunction]
    public static bool ColumnPrivilege(uint role, uint table, string column, string privilege)
        => new PgRole(role).HasColumnPrivilege(table, column, ParseColumn(privilege));

    /// <summary>
    /// Checks a column privilege by zero-based ordinal.
    /// </summary>
    /// <param name="role">The role's OID.</param>
    /// <param name="table">The table's OID.</param>
    /// <param name="ordinal">The column's zero-based ordinal.</param>
    /// <param name="privilege">The privilege's SQL keyword.</param>
    /// <returns>Whether the role holds the privilege.</returns>
    [PgFunction]
    public static bool ColumnOrdinalPrivilege(uint role, uint table, int ordinal, string privilege)
        => new PgRole(role).HasColumnPrivilege(table, ordinal, ParseColumn(privilege));

    /// <summary>
    /// Checks whether row-level security applies.
    /// </summary>
    /// <param name="role">The role's OID.</param>
    /// <param name="table">The table's OID.</param>
    /// <returns>Whether the table's policies apply to the role.</returns>
    [PgFunction]
    public static bool RowSecurityActive(uint role, uint table) => new PgRole(role).IsRowLevelSecurityActive(table);

    /// <summary>
    /// Checks a privilege on a configuration parameter.
    /// </summary>
    /// <param name="role">The role's OID.</param>
    /// <param name="parameter">The parameter's name.</param>
    /// <param name="privilege"><c>SET</c> or <c>ALTER SYSTEM</c>.</param>
    /// <returns>Whether the role holds the privilege.</returns>
    [PgFunction]
    public static bool ParameterPrivilege(uint role, string parameter, string privilege)
        => new PgRole(role).HasParameterPrivilege(parameter, privilege switch
        {
            "SET" => PgParameterPrivilege.Set,
            "ALTER SYSTEM" => PgParameterPrivilege.AlterSystem,
            _ => throw new ArgumentException("Unknown parameter privilege.", nameof(privilege)),
        });

    /// <summary>
    /// Runs one check that may fail, catches its error, and then runs SQL in the same call to show the backend still
    /// works.
    /// </summary>
    /// <param name="check">The check to run.</param>
    /// <param name="role">The role's OID.</param>
    /// <param name="other">The other role's or the relation's OID.</param>
    /// <returns>The answer or the error's SQLSTATE and message, followed by the result of a query.</returns>
    [PgFunction]
    public static string Attempt(string check, uint role, uint other)
    {
        PgRole subject = new(role);
        string outcome;
        try
        {
            outcome = check switch
            {
                "name" => subject.Name,
                "superuser" => subject.IsSuperuser.ToString(CultureInfo.InvariantCulture),
                "member" => subject.IsMemberOf(new PgRole(other)).ToString(CultureInfo.InvariantCulture),
                "privileges" => subject.HasPrivilegesOf(new PgRole(other)).ToString(CultureInfo.InvariantCulture),
                "set" => subject.CanSetRole(new PgRole(other)).ToString(CultureInfo.InvariantCulture),
                "table" => subject.HasTablePrivilege(other, PgTablePrivilege.Select).ToString(CultureInfo.InvariantCulture),
                "maintain" => subject.HasTablePrivilege(other, PgTablePrivilege.Maintain).ToString(CultureInfo.InvariantCulture),
                "column" => subject.HasColumnPrivilege(other, "missing_column", PgColumnPrivilege.Select).ToString(CultureInfo.InvariantCulture),
                "ordinal" => subject.HasColumnPrivilege(other, 1599, PgColumnPrivilege.Select).ToString(CultureInfo.InvariantCulture),
                "security" => subject.IsRowLevelSecurityActive(other).ToString(CultureInfo.InvariantCulture),
                "parameter" => subject.HasParameterPrivilege("ankus_role.setting", PgParameterPrivilege.Set).ToString(CultureInfo.InvariantCulture),
                _ => throw new ArgumentException("Unknown check.", nameof(check)),
            };
        }
        catch (PgException error)
        {
            outcome = error.SqlState + ":" + error.Message;
        }

        return outcome + "|" + Spi.ExecuteScalar<int>("SELECT 42").ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Runs every check many times, to measure their cost and the backend memory they keep.
    /// </summary>
    /// <param name="role">The role's OID.</param>
    /// <param name="group">A role the first may be a member of.</param>
    /// <param name="table">A table with a column named <c>name</c>.</param>
    /// <param name="count">How many times to run the checks.</param>
    /// <param name="measure">Whether to read the backend's memory use, which runs SQL.</param>
    /// <returns>
    /// The backend's used memory after the first tenth of the rounds and at the end, zero unless measured, the elapsed
    /// microseconds without the measurements, the number of checks and how many of them passed.
    /// </returns>
    [PgFunction]
    public static string Repeat(uint role, uint group, uint table, int count, bool measure)
    {
        const string Used = "SELECT sum(used_bytes)::bigint FROM pg_backend_memory_contexts";
        PgRole subject = new(role);
        PgRole other = new(group);
        long early = 0;
        int granted = 0;
        Stopwatch elapsed = Stopwatch.StartNew();
        for (int round = 1; round <= count; round++)
        {
            granted += subject.HasTablePrivilege(table, PgTablePrivilege.Insert) ? 1 : 0;
            granted += subject.HasColumnPrivilege(table, "name", PgColumnPrivilege.Update) ? 1 : 0;
            granted += subject.HasColumnPrivilege(table, 0, PgColumnPrivilege.Select) ? 1 : 0;
            granted += subject.IsRowLevelSecurityActive(table) ? 1 : 0;
            granted += subject.HasPrivilegesOf(other) ? 1 : 0;
            granted += subject.IsMemberOf(other) ? 1 : 0;
            granted += subject.Name.Length > 0 ? 1 : 0;
            if (measure && round == Math.Max(1, count / 10))
            {
                elapsed.Stop();
                early = Spi.ExecuteScalar<long>(Used);
                elapsed.Start();
            }
        }

        elapsed.Stop();
        long late = measure ? Spi.ExecuteScalar<long>(Used) : 0;
        return string.Create(CultureInfo.InvariantCulture,
            $"{early}|{late}|{(long)elapsed.Elapsed.TotalMicroseconds}|{7L * count}|{granted}");
    }

    /// <summary>
    /// Registers a commit callback, which runs after the transaction has ended, that reads the users and tries to find a
    /// role.
    /// </summary>
    [PgFunction]
    public static void RegisterCommitCheck()
    {
        s_commitCheck = null;
        _ = PgTransaction.RegisterCallback(PgTransactionEvent.Commit, static () =>
        {
            string found;
            try
            {
                found = PgRole.Find("ankus_missing_role") is null ? "null" : "found";
            }
            catch (PgException error)
            {
                found = error.SqlState + ":" + error.Message;
            }

            s_commitCheck = string.Create(CultureInfo.InvariantCulture, $"{PgRole.SessionUser.Oid}|{PgRole.CurrentUser.Oid}|{found}");
        });
    }

    /// <summary>
    /// Reports what the last commit callback saw.
    /// </summary>
    /// <returns>The session and current user OIDs and the outcome of finding a role, or null before a commit.</returns>
    [PgFunction]
    public static string? CommitCheck() => s_commitCheck;

    private static PgTablePrivilege ParseTable(string privilege) => privilege switch
    {
        "SELECT" => PgTablePrivilege.Select,
        "INSERT" => PgTablePrivilege.Insert,
        "UPDATE" => PgTablePrivilege.Update,
        "DELETE" => PgTablePrivilege.Delete,
        "TRUNCATE" => PgTablePrivilege.Truncate,
        "REFERENCES" => PgTablePrivilege.References,
        "TRIGGER" => PgTablePrivilege.Trigger,
        "MAINTAIN" => PgTablePrivilege.Maintain,
        _ => throw new ArgumentException("Unknown table privilege.", nameof(privilege)),
    };

    private static PgColumnPrivilege ParseColumn(string privilege) => privilege switch
    {
        "SELECT" => PgColumnPrivilege.Select,
        "INSERT" => PgColumnPrivilege.Insert,
        "UPDATE" => PgColumnPrivilege.Update,
        "REFERENCES" => PgColumnPrivilege.References,
        _ => throw new ArgumentException("Unknown column privilege.", nameof(privilege)),
    };
}

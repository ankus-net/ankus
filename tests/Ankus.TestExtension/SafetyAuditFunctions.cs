namespace Ankus.TestExtension;

/// <summary>
/// Reproduces the cases pgrx 0.20's safety audit tests: packed composites, widened array elements, unconvertible
/// SQL_ASCII text and MERGE results through SPI.
/// </summary>
public static class SafetyAuditFunctions
{
    /// <summary>
    /// Reads a composite as stored in a table, which PostgreSQL keeps with a one-byte header when it is this small.
    /// </summary>
    /// <param name="value">The stored composite, as the executor read it from the row.</param>
    /// <returns>Its two attributes.</returns>
    [PgFunction]
    public static string StoredCompositeArgument([PgSqlType("record", Schema = "pg_catalog")] PgDatum value)
    {
        PgHeapTuple tuple = value.CopyTo(PgMemoryContext.Current).Read<PgHeapTuple>();
        return $"{tuple.Get<string>(0)}|{tuple.Get<int>(1)}";
    }

    /// <summary>
    /// Compares each array element's datum bits with the same value read as a scalar, which PostgreSQL widens as
    /// <c>fetch_att</c> does: sign-extended for <c>int2</c> and <c>int4</c>, as C <c>char</c> for <c>"char"</c>.
    /// </summary>
    /// <returns>For each type, the element's and the scalar's datum bits in hexadecimal.</returns>
    [PgFunction]
    public static string ArrayElementsWidenLikeValues()
    {
        return string.Join(",",
            SameBits("SELECT ARRAY[-1]::int2[]", "SELECT (-1)::int2"),
            SameBits("SELECT ARRAY[-1]::int4[]", "SELECT (-1)::int4"),
            // PostgreSQL 15 added the \ooo input form for "char"; the integer cast makes the 0xFF byte on every major.
            SameBits(@"SELECT ARRAY[(-1)::""char""]", @"SELECT (-1)::""char"""),
            SameBits("SELECT ARRAY[4294967295]::oid[]", "SELECT 4294967295::oid"),
            SameBits("SELECT ARRAY['4294967295'::xid]", "SELECT '4294967295'::xid"),
            SameBits("SELECT ARRAY[-1.5]::float4[]", "SELECT (-1.5)::float4"));
    }

    private static string SameBits(string arraySql, string valueSql)
    {
        PgAnyArray array = Spi.ExecuteScalar<PgDatum>(arraySql).Read<PgAnyArray>();
        return $"{(ulong)array[0]!.Datum.DangerousGetBits():x16}/{(ulong)Spi.ExecuteScalar<PgDatum>(valueSql).DangerousGetBits():x16}";
    }

    /// <summary>
    /// Reads a SQL_ASCII <c>text[]</c> holding a byte that isn't UTF-8 as <c>string[]</c>.
    /// </summary>
    /// <returns>The SQLSTATE of the failed read and a later query's value.</returns>
    [PgFunction]
    public static string SqlAsciiArrayAsStrings()
    {
        string state;
        try
        {
            _ = Spi.ExecuteScalar<string[]>("SELECT ARRAY[convert_from('\\xe9', 'SQL_ASCII'), 'ok']");
            state = "read";
        }
        catch (PgException error)
        {
            state = error.SqlState;
        }

        return state + "|" + Spi.ExecuteScalar<int>("SELECT 42");
    }

    /// <summary>
    /// Runs MERGE ... RETURNING through SPI and reads its rows.
    /// </summary>
    /// <returns>Each returned row's action, key and value, in key order.</returns>
    [PgFunction]
    public static string MergeReturningThroughSpi()
    {
        Spi.Execute("CREATE TEMP TABLE merge_target(id integer PRIMARY KEY, value integer)");
        Spi.Execute("INSERT INTO merge_target VALUES (1, 10)");
        SpiResult rows = Spi.Query("""
            MERGE INTO merge_target t USING (VALUES (1, 11), (2, 20)) s(id, value) ON t.id = s.id
            WHEN MATCHED THEN UPDATE SET value = s.value
            WHEN NOT MATCHED THEN INSERT VALUES (s.id, s.value)
            RETURNING merge_action(), t.id, t.value
            """);
        return string.Join(",", rows.OrderBy(static row => row.Get<int>(1))
            .Select(static row => row.Get<string>(0) + ":" + row.Get<int>(1) + ":" + row.Get<int>(2)));
    }
}

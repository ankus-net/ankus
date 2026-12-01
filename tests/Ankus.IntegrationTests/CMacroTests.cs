using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Calls the functions Ankus generates for PostgreSQL's function-like macros in a backend, as pgrx's guide and tests call
/// its generated macros on PostgreSQL 15 and later.
/// </summary>
[TestClass]
public sealed class CMacroTests(TestContext context)
{
    /// <summary>
    /// Scalar macros follow their C definitions: BUFFERALIGN rounds to 32 bytes, ACL_GRANT_OPTION_FOR shifts into the
    /// upper half of the selected version's AclMode, 32 bits on PostgreSQL 15 and 64 bits later, and ACL_OPTION_TO_PRIVS
    /// shifts back, PGLZ_MAX_OUTPUT adds four bytes, Min picks the overload of its operands, and TransactionIdAdvance
    /// wraps past the special transaction IDs to 3.
    /// </summary>
    [TestMethod]
    public Task ScalarMacrosFollowTheirDefinitions()
        => CheckAsync("SELECT datatype.scalar_macros()",
            $"64|{(PostgresFixture.Cluster.Installation.Version.Major == 15 ? 65536 : 4294967296)}|1|1028|3|-1|3");

    /// <summary>
    /// makeNode allocates a zeroed node with its type's tag, IsA tests it by type, castNode returns it unchanged,
    /// NodeSetTag tags a node in place, and palloc_object allocates storage of its type's size.
    /// </summary>
    [TestMethod]
    public Task NodeTypeMacrosTakeTypeArguments()
        => CheckAsync("SELECT datatype.node_type_macros()", "True|True|True|False|True|True|-7");

    /// <summary>
    /// InHotStandby reads a primary's standby state, CHECK_FOR_INTERRUPTS returns with no interrupt pending,
    /// PG_RETURN_DATUM returns its Datum, and NameStr points into the NameData it is given.
    /// </summary>
    [TestMethod]
    public Task BackendMacrosReadBackendState()
        => CheckAsync("SELECT datatype.backend_macros()", "False|42|True|pg");

    /// <summary>
    /// GET_STRING_RELOPTION reads the offset its member holds and returns NULL for zero, multi_for_advance_cell assigns a
    /// list's cell at the index its member holds and NULL past the end, and lengthof counts a name's NAMEDATALEN characters.
    /// </summary>
    [TestMethod]
    public Task MemberMacrosTakeMemberAddresses()
        => CheckAsync("SELECT datatype.member_macros()", "ok|True|True|20|True|True|64");

    private async Task CheckAsync(string sql, string expected)
    {
        if (PostgresFixture.Cluster.Installation.Version.Major < 15)
        {
            Assert.Inconclusive("Generated macro functions need PostgreSQL 15 or later, as pgrx 0.20's generated macros do.");
        }

        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        Assert.AreEqual(expected, await command.ExecuteScalarAsync(context.CancellationToken));
    }
}

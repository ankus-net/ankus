using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Executes generated PostgreSQL node casts against their real native allocation and lifetime contracts.
/// </summary>
/// <param name="context">The test's cancellation context.</param>
[TestClass]
public sealed partial class NodeTests(TestContext context)
{
    /// <summary>
    /// pgrx's RangeTblRef roundtrip preserves the original address, tag, index and shared mutation.
    /// </summary>
    /// <param name="raw">Whether the root view starts with an explicit raw extent.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task RangeTableNodeRoundtripPreservesNativeValueAndAddress(bool raw)
        => CheckAsync($"SELECT datatype.node_range_table_roundtrip({raw})", "9|73|True|True|True");

    /// <summary>
    /// Raw node pointers test and cast by tag, keep their address, and treat NULL as no match, as pgrx's
    /// <c>PgNode::is_a_ptr</c> and <c>try_cast_ptr</c> do.
    /// </summary>
    [TestMethod]
    public Task RawNodePointersCastByTag()
        => CheckAsync("SELECT datatype.node_raw_pointer_casts()", "True|True|True|True");

    /// <summary>
    /// Nodes allocate and test by type with the selected headers' tag of the type's name, as pgrx 0.20's
    /// <c>makeNode!</c> and <c>IsA!</c> do, and the server reads the allocated node by that tag.
    /// </summary>
    [TestMethod]
    public Task NodesAllocateAndTestByType()
        => CheckAsync("SELECT datatype.node_typed_tags()", "True|True|{RANGETBLREF :rtindex 5}|True");

    /// <summary>
    /// Native AlternativeSubPlan casts through Expr and Node retain identity while rejecting an unrelated Var.
    /// </summary>
    [TestMethod]
    public Task NativeInheritanceRetainsTagAndRejectsUnrelatedNodes()
        => CheckAsync("SELECT datatype.node_inheritance()", "True|True|True|True");

    /// <summary>
    /// Both native OpExpr aliases retain their distinct tags, shared address and OID payload.
    /// </summary>
    /// <param name="nullIf">Whether to use NullIfExpr rather than DistinctExpr.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task NativeAliasesRetainExactTagsAndSharedPayload(bool nullIf)
        => CheckAsync($"SELECT datatype.node_alias({nullIf})", "True|711|True|True");

    /// <summary>
    /// pgrx's value casts through the server's own bindings: before PostgreSQL 15 each Value tag keeps its payload
    /// through Node, and later a ValUnion holding a String reads as Node and String but never as the union itself.
    /// </summary>
    [TestMethod]
    public Task ValueNodesCastByServerVersion()
        => CheckAsync("SELECT datatype.node_value_cast()", PostgresFixture.Cluster.Installation.Version.Major < 15
            ? "True:42|True:True|True:True|True:True|True:True"
            : "True:True|True|True");

    /// <summary>
    /// A measured ABI mismatch crosses the guarded native diagnostic boundary and leaves the same backend usable.
    /// </summary>
    [TestMethod]
    public async Task IncompatibleBindingRaisesOwnedNativeErrorAndRecovers()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        int backend = connection.ProcessID;
        await using var command = new NpgsqlCommand("SELECT datatype.node_incompatible_binding()", connection);
        PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() => command.ExecuteScalarAsync(token));
        Assert.AreEqual("0A000", error.SqlState);
        Assert.AreEqual("the generated binding does not match the active extension's PostgreSQL ABI", error.MessageText);
        command.CommandText = "SELECT datatype.node_range_table_roundtrip(false)";
        Assert.AreEqual("9|73|True|True|True", await command.ExecuteScalarAsync(token));
        command.CommandText = "SELECT pg_backend_pid()";
        Assert.AreEqual(backend, await command.ExecuteScalarAsync(token));
    }

    /// <summary>
    /// Root views retain full allocation bounds through growth and shrink without reviving incomplete source views.
    /// </summary>
    [TestMethod]
    public Task NodeViewsRevalidateAllocationBoundsAndRelease()
        => CheckAsync("SELECT datatype.node_allocation_bounds()", "9|True|True|True|0|True|True");

    /// <summary>
    /// An expired raw cast cannot capture a new anchor generation even while its external bytes remain valid.
    /// </summary>
    /// <param name="delete">Whether anchor cleanup deletes or resets the context.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public Task RawNodeCastsRetainTheirOriginalAnchorGeneration(bool delete)
        => CheckAsync($"SELECT datatype.node_raw_anchor({delete})", $"True|True|True|9|{(delete ? -1 : 9)}|True");

    private async Task CheckAsync(string sql, string expected)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        int backend = connection.ProcessID;
        await using var command = new NpgsqlCommand(sql, connection);
        Assert.AreEqual(expected, await command.ExecuteScalarAsync(token));
        command.CommandText = "SELECT 42, pg_backend_pid()";
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(token);
        Assert.IsTrue(await reader.ReadAsync(token));
        Assert.AreEqual(42, reader.GetInt32(0));
        Assert.AreEqual(backend, reader.GetInt32(1));
        Assert.IsFalse(await reader.ReadAsync(token));
    }
}

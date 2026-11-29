using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Verifies the tree walker and mutator wrappers, which take the same typed callbacks on every major.
/// </summary>
/// <param name="context">The per-test cancellation context.</param>
[TestClass]
public sealed class TreeWalkerTests(TestContext context)
{
    /// <summary>
    /// A managed walker counts a raw parse tree's column references through <c>raw_expression_tree_walker</c>, and a
    /// managed mutator rewrites a constant through <c>expression_tree_mutator</c>, as pgrx 0.20.1's tree walker tests do.
    /// </summary>
    [TestMethod]
    public async Task ManagedCallbacksWalkAndMutateNodeTrees()
    {
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(context.CancellationToken);
        await using var command = new NpgsqlCommand(
            "SELECT datatype.count_column_references('SELECT a + b FROM t WHERE c = 1'), datatype.increment_constant(41)", connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(context.CancellationToken);
        Assert.IsTrue(await reader.ReadAsync(context.CancellationToken));
        Assert.AreEqual(3, reader.GetInt32(0));
        Assert.AreEqual("42|True", reader.GetString(1));
    }
}

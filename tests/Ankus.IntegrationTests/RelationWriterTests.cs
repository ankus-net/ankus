using System.Globalization;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Applies row changes through <c>PgRelationWriter</c> inside PostgreSQL, as a logical replication apply worker does,
/// and checks the table, its constraints and its triggers.
/// </summary>
/// <param name="context">The current cancellation and diagnostic context.</param>
[TestClass]
public sealed class RelationWriterTests(TestContext context)
{
    private const string ReplicatedColumns = "id integer PRIMARY KEY, name text, amount numeric DEFAULT 7, note text DEFAULT 'default', payload bytea";

    /// <summary>
    /// Inserts, updates and deletes by the primary key, and finds rows by it, with each change visible to the next.
    /// </summary>
    [TestMethod]
    public async Task WritersApplyChangesByKey()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            Assert.AreEqual("True|True|False|2|zwei|True", await ScalarAsync<string>(connection,
                $"SELECT datatype.writer_apply('{table}'::regclass::oid)", token));
            Assert.AreEqual("1:one;2:zwei", await ScalarAsync<string>(connection,
                $"SELECT string_agg(id || ':' || name, ';' ORDER BY id) FROM {table}", token));
        });

    /// <summary>
    /// Rows in logical replication's form go through each type's input or receive function. An insert fills columns
    /// it does not send with their defaults while a sent NULL stays NULL, and an update keeps the values of columns it
    /// does not send.
    /// </summary>
    [TestMethod]
    public async Task ReplicatedRowsUseInputFunctionsAndDefaults()
        => await WithTableAsync(ReplicatedColumns, async (connection, table, token) =>
        {
            Assert.AreEqual("True|True|False|uno", await ScalarAsync<string>(connection,
                $"SELECT datatype.writer_apply_replicated('{table}'::regclass::oid)", token));
            Assert.AreEqual("1|uno|7|<null>|\\x00ff", await ScalarAsync<string>(connection,
                $"SELECT string_agg(id || '|' || name || '|' || amount || '|' || coalesce(note, '<null>') || '|' || payload::text, ';') FROM {table}", token));
        });

    /// <summary>
    /// An invalid text value, a binary value with bytes left over, and text that is not valid in the database
    /// encoding fail with PostgreSQL's errors, and the session keeps working.
    /// </summary>
    /// <param name="column">The column to set.</param>
    /// <param name="binary">Whether the value is in binary form.</param>
    /// <param name="value">The value as a <c>bytea</c> literal.</param>
    /// <param name="sqlState">The expected SQLSTATE.</param>
    [TestMethod]
    [DataRow("id", false, "\\x78", "22P02")]
    [DataRow("id", true, "\\x0000000102", "22P03")]
    [DataRow("name", false, "\\xff", "22021")]
    public async Task InvalidReplicatedValuesFail(string column, bool binary, string value, string sqlState)
        => await WithTableAsync(ReplicatedColumns, async (connection, table, token) =>
        {
            PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() => ExecuteAsync(connection,
                $"SELECT datatype.writer_insert_replicated('{table}'::regclass::oid, '{column}', {binary}, '{value}'::bytea)", token));
            Assert.AreEqual(sqlState, error.SqlState, error.MessageText);
            Assert.AreEqual(0L, await ScalarAsync<long>(connection, $"SELECT count(*) FROM {table}", token));
        });

    /// <summary>
    /// A table whose replica identity is <c>FULL</c> and that has no key matches a row by all of its columns.
    /// </summary>
    [TestMethod]
    public async Task TablesWithoutKeysMatchWholeRows()
        => await WithTableAsync("id integer, name text", async (connection, table, token) =>
        {
            await ExecuteAsync(connection, $"ALTER TABLE {table} REPLICA IDENTITY FULL; INSERT INTO {table} VALUES (1, 'one')", token);
            Assert.IsTrue(await ScalarAsync<bool>(connection, $"SELECT datatype.writer_update_without_key('{table}'::regclass::oid)", token));
            Assert.AreEqual("uno", await ScalarAsync<string>(connection, $"SELECT name FROM {table}", token));
        });

    /// <summary>
    /// A unique index and a check constraint reject rows with their usual errors, and the session keeps working.
    /// </summary>
    /// <param name="id">The row's id.</param>
    /// <param name="sqlState">The expected SQLSTATE.</param>
    [TestMethod]
    [DataRow(1, "23505")]
    [DataRow(-1, "23514")]
    public async Task ConstraintsRejectRows(int id, string sqlState)
        => await WithTableAsync("id integer PRIMARY KEY CHECK (id > 0), name text", async (connection, table, token) =>
        {
            await ExecuteAsync(connection, $"INSERT INTO {table} VALUES (1, 'one')", token);
            PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() =>
                ExecuteAsync(connection, $"SELECT datatype.writer_insert('{table}'::regclass::oid, {id}, 'dup')", token));
            Assert.AreEqual(sqlState, error.SqlState);
            Assert.AreEqual(1L, await ScalarAsync<long>(connection, $"SELECT count(*) FROM {table}", token));
        });

    /// <summary>
    /// Ordinary row triggers fire for the writer's changes, before and after each row, unless
    /// <c>session_replication_role</c> is <c>replica</c>, when only triggers enabled for replicas fire.
    /// </summary>
    [TestMethod]
    public async Task RowTriggersFollowTheReplicationRole()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            string log = table + "_log";
            await ExecuteAsync(connection, $"""
                CREATE TABLE {log}(event text);
                CREATE FUNCTION {log}_before() RETURNS trigger LANGUAGE plpgsql AS
                    $$BEGIN INSERT INTO {log} VALUES ('before ' || NEW.id); NEW.name := upper(NEW.name); RETURN NEW; END$$;
                CREATE FUNCTION {log}_after() RETURNS trigger LANGUAGE plpgsql AS
                    $$BEGIN INSERT INTO {log} VALUES ('after ' || NEW.id); RETURN NULL; END$$;
                CREATE TRIGGER before_row BEFORE INSERT ON {table} FOR EACH ROW EXECUTE FUNCTION {log}_before();
                CREATE TRIGGER after_row AFTER INSERT ON {table} FOR EACH ROW EXECUTE FUNCTION {log}_after();
                """, token);
            await ExecuteAsync(connection, $"SELECT datatype.writer_insert('{table}'::regclass::oid, 1, 'origin')", token);
            await ExecuteAsync(connection, "SET session_replication_role = replica", token);
            await ExecuteAsync(connection, $"SELECT datatype.writer_insert('{table}'::regclass::oid, 2, 'replica')", token);
            await ExecuteAsync(connection, "RESET session_replication_role", token);
            Assert.AreEqual("before 1;after 1", await ScalarAsync<string>(connection, $"SELECT string_agg(event, ';' ORDER BY event DESC) FROM {log}", token));
            Assert.AreEqual("1:ORIGIN;2:replica", await ScalarAsync<string>(connection,
                $"SELECT string_agg(id || ':' || name, ';' ORDER BY id) FROM {table}", token));
            await ExecuteAsync(connection, $"DROP TABLE {log}; DROP FUNCTION {log}_before() CASCADE; DROP FUNCTION {log}_after() CASCADE;", token);
        });

    /// <summary>
    /// A change's <c>AFTER</c> triggers fire as soon as the change completes, as the built-in apply worker fires them,
    /// without waiting for the writer to be disposed.
    /// </summary>
    [TestMethod]
    public async Task AfterTriggersFireAsEachChangeCompletes()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            string log = table + "_log";
            await ExecuteAsync(connection, $"""
                CREATE TABLE {log}(id integer);
                CREATE FUNCTION {log}_after() RETURNS trigger LANGUAGE plpgsql AS
                    $$BEGIN INSERT INTO {log} VALUES (NEW.id); RETURN NULL; END$$;
                CREATE TRIGGER after_row AFTER INSERT ON {table} FOR EACH ROW EXECUTE FUNCTION {log}_after();
                """, token);
            Assert.AreEqual("1|2|2", await ScalarAsync<string>(connection,
                $"SELECT datatype.writer_after_each_change('{table}'::regclass::oid, '{log}'::regclass::oid)", token));
            await ExecuteAsync(connection, $"DROP TABLE {log}; DROP FUNCTION {log}_after() CASCADE;", token);
        });

    /// <summary>
    /// A writer checks the role's table privilege and, as the built-in apply worker does, refuses a table whose
    /// row-level security applies to the role, because the executor's replication helpers do not apply policies.
    /// </summary>
    [TestMethod]
    public async Task WritersCheckPrivilegesAndRowSecurity()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(token);
            string role = "writer_user_" + Guid.NewGuid().ToString("N");
            string relation = await ScalarAsync<string>(connection, $"SELECT '{table}'::regclass::oid::text", token);
            await ExecuteAsync(connection, $"CREATE ROLE {role}; GRANT USAGE ON SCHEMA datatype TO {role}; SET LOCAL ROLE {role}", token);
            await transaction.SaveAsync("denied", token);
            PostgresException denied = await Assert.ThrowsExactlyAsync<PostgresException>(() =>
                ExecuteAsync(connection, $"SELECT datatype.writer_insert({relation}, 1, 'one')", token));
            Assert.AreEqual(PostgresErrorCodes.InsufficientPrivilege, denied.SqlState);
            Assert.AreEqual($"permission denied for table {table["tests.".Length..]}", denied.MessageText);
            await transaction.RollbackAsync("denied", token);

            await ExecuteAsync(connection, $"RESET ROLE; GRANT INSERT ON {table} TO {role}; ALTER TABLE {table} ENABLE ROW LEVEL SECURITY; SET LOCAL ROLE {role}", token);
            await transaction.SaveAsync("secured", token);
            PostgresException secured = await Assert.ThrowsExactlyAsync<PostgresException>(() =>
                ExecuteAsync(connection, $"SELECT datatype.writer_insert({relation}, 1, 'one')", token));
            Assert.AreEqual(PostgresErrorCodes.FeatureNotSupported, secured.SqlState);
            Assert.AreEqual($"user \"{role}\" cannot replicate into relation with row-level security enabled: \"{table["tests.".Length..]}\"",
                secured.MessageText);
            await transaction.RollbackAsync("secured", token);

            await ExecuteAsync(connection, $"RESET ROLE; ALTER TABLE {table} DISABLE ROW LEVEL SECURITY; SET LOCAL ROLE {role}", token);
            await ExecuteAsync(connection, $"SELECT datatype.writer_insert({relation}, 1, 'one')", token);
            await ExecuteAsync(connection, "RESET ROLE", token);
            Assert.AreEqual(1L, await ScalarAsync<long>(connection, $"SELECT count(*) FROM {table}", token));
            await transaction.RollbackAsync(token);
        });

    /// <summary>
    /// A transaction cannot commit while a writer is open; the transaction rolls back and the session keeps working.
    /// </summary>
    [TestMethod]
    public async Task OpenWritersBlockCommit()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() =>
                ExecuteAsync(connection, $"SELECT datatype.writer_left_open('{table}'::regclass::oid)", token));
            Assert.AreEqual("25000", error.SqlState);
            Assert.AreEqual("a relation writer is still open at commit", error.MessageText);
            Assert.AreEqual(0L, await ScalarAsync<long>(connection, $"SELECT count(*) FROM {table}", token));
            await ExecuteAsync(connection, $"SELECT datatype.writer_insert('{table}'::regclass::oid, 1, 'after')", token);
            Assert.AreEqual(1L, await ScalarAsync<long>(connection, $"SELECT count(*) FROM {table}", token));
        });

    /// <summary>
    /// Many writers for one table can be open at once, each finds its own state, and disposing them in either order
    /// closes every one, so the transaction commits.
    /// </summary>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ManyOpenWritersCloseInEitherOrder(bool newestFirst)
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            await ExecuteAsync(connection,
                $"SELECT datatype.writer_open_many('{table}'::regclass::oid, 500, {(newestFirst ? "true" : "false")})", token);
            Assert.AreEqual(500L, await ScalarAsync<long>(connection, $"SELECT count(DISTINCT id) FROM {table}", token));
        });

    /// <summary>
    /// A writer left open in a subtransaction that rolls back closes with it, so the transaction still commits.
    /// </summary>
    [TestMethod]
    public async Task RolledBackSubtransactionsCloseTheirWriters()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            await ExecuteAsync(connection, $$"""
                DO $$
                BEGIN
                    PERFORM datatype.writer_left_open('{{table}}'::regclass::oid);
                    RAISE EXCEPTION 'roll back';
                EXCEPTION WHEN raise_exception THEN
                    PERFORM datatype.writer_insert('{{table}}'::regclass::oid, 2, 'after');
                END
                $$
                """, token);
            Assert.AreEqual("2|after", await ScalarAsync<string>(connection, $"SELECT string_agg(id || '|' || name, ';') FROM {table}", token));
        });

    /// <summary>
    /// Opening a writer starts no subtransaction, whether it receives the table's descriptor or reuses the one an
    /// earlier writer received, since each subtransaction's end walks state that grows with the backend's relations
    /// (#111). Nor do inserts, updates, deletes and lookups, by key or with replicated rows set from text and binary
    /// values. PostgreSQL reports each subtransaction start at DEBUG5.
    /// </summary>
    [TestMethod]
    public async Task OpeningWritersStartsNoSubtransaction()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(token);
            await ExecuteAsync(connection, $"""
                CREATE TABLE {table}_other(id integer PRIMARY KEY, name text);
                CREATE TABLE {table}_keyed(id integer PRIMARY KEY, name text);
                CREATE TABLE {table}_replicated({ReplicatedColumns});
                """, token);
            await ExecuteAsync(connection, $"SELECT datatype.writer_insert('{table}'::regclass::oid, 1, 'warm')", token);
            await ExecuteAsync(connection, "SET LOCAL client_min_messages = debug5", token);
            var notices = new List<PostgresNotice>();
            connection.Notice += (_, args) => notices.Add(args.Notice);
            await ExecuteAsync(connection, $"""
                SELECT datatype.writer_insert('{table}'::regclass::oid, 2, 'reused');
                SELECT datatype.writer_insert('{table}_other'::regclass::oid, 1, 'received');
                ALTER TABLE {table} ADD COLUMN note text;
                SELECT datatype.writer_insert('{table}'::regclass::oid, 3, 'changed');
                SELECT datatype.writer_apply('{table}_keyed'::regclass::oid);
                SELECT datatype.writer_apply_replicated('{table}_replicated'::regclass::oid);
                """, token);
            Assert.AreEqual(0, notices.Count(static notice => notice.MessageText.StartsWith("StartSubTransaction", StringComparison.Ordinal)));
            await ExecuteAsync(connection, "SET LOCAL client_min_messages = notice", token);
            Assert.AreEqual("1:warm;2:reused;3:changed", await ScalarAsync<string>(connection,
                $"SELECT string_agg(id || ':' || name, ';' ORDER BY id) FROM {table}", token));
            Assert.AreEqual(1L, await ScalarAsync<long>(connection, $"SELECT count(*) FROM {table}_other", token));
            Assert.AreEqual("1:one;2:zwei", await ScalarAsync<string>(connection,
                $"SELECT string_agg(id || ':' || name, ';' ORDER BY id) FROM {table}_keyed", token));
            Assert.AreEqual("1:uno", await ScalarAsync<string>(connection,
                $"SELECT string_agg(id || ':' || name, ';' ORDER BY id) FROM {table}_replicated", token));
            await transaction.RollbackAsync(token);
        });

    /// <summary>
    /// Finding a row reports the transaction that wrote it; without commit timestamps the time is unknown and the
    /// origin is zero.
    /// </summary>
    [TestMethod]
    public async Task FoundRowsReportTheirTransaction()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            await ExecuteAsync(connection, $"INSERT INTO {table} VALUES (1, 'one')", token);
            string xmin = await ScalarAsync<string>(connection, $"SELECT xmin::text FROM {table}", token);
            Assert.AreEqual("0|False|" + xmin, await ScalarAsync<string>(connection,
                $"SELECT datatype.writer_find_commit('{table}'::regclass::oid, 1)", token));
        });

    /// <summary>
    /// A writer frees each change's memory before the next, as the apply worker resets its per-message context, so a
    /// long transaction's memory does not grow with its rows. <c>pg_backend_memory_contexts</c> starts in
    /// PostgreSQL 14.
    /// </summary>
    [TestMethod]
    public async Task WriterMemoryStaysBounded()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            if (await ScalarAsync<int>(connection, "SELECT current_setting('server_version_num')::integer", token) < 140000)
            {
                return;
            }

            string[] used = (await ScalarAsync<string>(connection, $"SELECT datatype.writer_memory('{table}'::regclass::oid, 50000)", token)).Split('|');
            long growth = long.Parse(used[1], CultureInfo.InvariantCulture) - long.Parse(used[0], CultureInfo.InvariantCulture);
            Assert.IsLessThan(1024 * 1024, growth, $"Memory grew by {growth} bytes over 49,000 rows.");
            Assert.AreEqual(50000L, await ScalarAsync<long>(connection, $"SELECT count(*) FROM {table} WHERE name = 'row ' || id", token));
        });

    /// <summary>
    /// Writers for one table share a descriptor until the table changes, whether this transaction or another session
    /// changes it.
    /// </summary>
    [TestMethod]
    public async Task WritersSeeTableChanges()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            Assert.AreEqual("True|False|id,name,extra", await ScalarAsync<string>(connection,
                $"SELECT datatype.writer_descriptor_after_alter('{table}'::regclass::oid, 'ALTER TABLE {table} ADD COLUMN extra integer')", token));
            Assert.AreEqual("1:one:5", await ScalarAsync<string>(connection, $"SELECT id || ':' || name || ':' || extra FROM {table}", token));
            await using NpgsqlConnection other = await PostgresFixture.Cluster.OpenConnectionAsync(token);
            await ExecuteAsync(other, $"ALTER TABLE {table} RENAME COLUMN name TO label; ALTER TABLE {table} DROP COLUMN extra", token);
            Assert.AreEqual("id,label", await ScalarAsync<string>(connection, $"SELECT datatype.writer_columns('{table}'::regclass::oid)", token));
        });

    /// <summary>
    /// A writer opened after a change to the table is rolled back to a savepoint gets the columns the table has again.
    /// </summary>
    [TestMethod]
    public async Task WritersSeeRolledBackTableChanges()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(token);
            string columns = $"SELECT datatype.writer_columns('{table}'::regclass::oid)";
            Assert.AreEqual("id,name", await ScalarAsync<string>(connection, columns, token));
            await ExecuteAsync(connection, $"SAVEPOINT altered; ALTER TABLE {table} ADD COLUMN extra integer", token);
            Assert.AreEqual("id,name,extra", await ScalarAsync<string>(connection, columns, token));
            await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT altered", token);
            Assert.AreEqual("id,name", await ScalarAsync<string>(connection, columns, token));
            await transaction.RollbackAsync(token);
        });

    /// <summary>
    /// Opening writers for many tables adds nothing to PostgreSQL's type cache, because before PostgreSQL 18 every
    /// relcache invalidation walks all of its entries, so DDL after writing to many tables slowed with each table
    /// (#119). <c>pg_backend_memory_contexts</c> starts in PostgreSQL 14 and names a hash table's context after the
    /// table, and a backend that never needed the type cache has none.
    /// </summary>
    [TestMethod]
    public async Task OpeningWritersAddsNoTypeCacheEntries()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            if (await ScalarAsync<int>(connection, "SELECT current_setting('server_version_num')::integer", token) < 140000)
            {
                return;
            }

            await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(token);
            await ExecuteAsync(connection, $"""
                DO $$
                BEGIN
                    FOR n IN 1..500 LOOP
                        EXECUTE format('CREATE TABLE %s_%s(id integer PRIMARY KEY, name text)', '{table}', n);
                    END LOOP;
                END
                $$
                """, token);
            const string Cache = "SELECT coalesce(sum(total_bytes), 0)::bigint FROM pg_backend_memory_contexts WHERE name = 'Type information cache'";
            string tables = $"SELECT count(datatype.writer_columns(oid)) FROM pg_class WHERE relname ~ '^{table["tests.".Length..]}_[0-9]+$'";
            Assert.AreEqual("id,name", await ScalarAsync<string>(connection, $"SELECT datatype.writer_columns('{table}'::regclass::oid)", token));
            long before = await ScalarAsync<long>(connection, Cache, token);
            Assert.AreEqual(500L, await ScalarAsync<long>(connection, tables, token));
            long growth = await ScalarAsync<long>(connection, Cache, token) - before;
            Assert.IsLessThan(8192, growth, $"The type cache grew by {growth} bytes over 500 tables.");
            await transaction.RollbackAsync(token);
        });

    /// <summary>
    /// Creates a table with the given columns, runs the test, and drops the table.
    /// </summary>
    /// <summary>
    /// <c>FindConflict</c> finds the row an insert would collide with by the replica identity, then by another unique
    /// index, and names the index. It skips expression and partial indexes, a NULL never conflicts in an ordinary
    /// unique index, and an unsent column counts as NULL.
    /// </summary>
    /// <param name="replicated">Whether to search with a row in logical replication's form.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConflictsAreFoundThroughUniqueIndexes(bool replicated)
        => await WithTableAsync("id integer PRIMARY KEY, code text UNIQUE, tag text", async (connection, table, token) =>
        {
            string name = table["tests.".Length..];
            await ExecuteAsync(connection, $"""
                CREATE UNIQUE INDEX {name}_lower ON {table} (lower(code));
                CREATE UNIQUE INDEX {name}_tag ON {table} (tag) WHERE tag <> '';
                INSERT INTO {table} VALUES (1, 'a', 'x'), (2, NULL, NULL);
                """, token);
            async Task<string> FindAsync(int id, string? code, string? tag) => await ScalarAsync<string>(connection,
                $"SELECT datatype.writer_find_conflict('{table}'::regclass::oid, {replicated}, {id}, " +
                $"{(code is null ? "NULL" : $"'{code}'")}, {(tag is null ? "NULL" : $"'{tag}'")})", token);

            Assert.AreEqual($"1:{name}_pkey", await FindAsync(1, "z", null));
            Assert.AreEqual($"1:{name}_code_key", await FindAsync(3, "a", null));
            Assert.AreEqual("none", await FindAsync(3, "b", null));
            Assert.AreEqual("none", await FindAsync(3, null, null));
            Assert.AreEqual("none", await FindAsync(3, "A", null));
            Assert.AreEqual("none", await FindAsync(3, "c", "x"));
            string[] skipped = ["(3, 'A', NULL)", "(3, 'c', 'x')"];
            foreach (string values in skipped)
            {
                PostgresException duplicate = await Assert.ThrowsExactlyAsync<PostgresException>(() =>
                    ExecuteAsync(connection, $"INSERT INTO {table} VALUES {values}", token));
                Assert.AreEqual(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
            }
        });

    /// <summary>
    /// In a unique index whose NULLs are not distinct, available from PostgreSQL 15, a NULL conflicts with a NULL.
    /// </summary>
    [TestMethod]
    public async Task NullsConflictWhereTheIndexTreatsThemAsEqual()
    {
        if (PostgresFixture.Cluster.Installation.Version.Major < 15)
        {
            Assert.Inconclusive("UNIQUE NULLS NOT DISTINCT needs PostgreSQL 15 or later.");
        }

        await WithTableAsync("id integer PRIMARY KEY, code text UNIQUE NULLS NOT DISTINCT, tag text", async (connection, table, token) =>
        {
            await ExecuteAsync(connection, $"INSERT INTO {table} VALUES (1, NULL, NULL)", token);
            Assert.AreEqual($"1:{table["tests.".Length..]}_code_key", await ScalarAsync<string>(connection,
                $"SELECT datatype.writer_find_conflict('{table}'::regclass::oid, false, 2, NULL, NULL)", token));
        });
    }

    /// <summary>
    /// Buffered inserts reach the table a thousand at a time, on <c>Flush</c> and before another operation, with their
    /// AFTER triggers, and in the order the writer received them.
    /// </summary>
    [TestMethod]
    public async Task BufferedInsertsAreWrittenInBatches()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            string log = table + "_log";
            await ExecuteAsync(connection, $"""
                CREATE TABLE {log}(id integer);
                CREATE FUNCTION {log}_after() RETURNS trigger LANGUAGE plpgsql AS
                    $$BEGIN INSERT INTO {log} VALUES (NEW.id); RETURN NULL; END$$;
                CREATE TRIGGER after_row AFTER INSERT ON {table} FOR EACH ROW EXECUTE FUNCTION {log}_after();
                """, token);
            Assert.AreEqual("2000|2500|True|2501", await ScalarAsync<string>(connection,
                $"SELECT datatype.writer_insert_buffered('{table}'::regclass::oid, 2500)", token));
            Assert.AreEqual("2501|1|2501|updated", await ScalarAsync<string>(connection,
                $"SELECT count(*) || '|' || min(id) || '|' || max(id) || '|' || max(name) FILTER (WHERE id = 2501) FROM {table}", token));
            Assert.AreEqual(2501L, await ScalarAsync<long>(connection, $"SELECT count(DISTINCT id) FROM {log}", token));
            await ExecuteAsync(connection, $"DROP TABLE {log}; DROP FUNCTION {log}_after() CASCADE;", token);
        });

    /// <summary>
    /// As with COPY, a table with a BEFORE row trigger or a volatile default receives each buffered row at once.
    /// </summary>
    /// <param name="setup">SQL that gives the table a reason to write each row at once, with <c>{0}</c> for its name.</param>
    [TestMethod]
    [DataRow("CREATE FUNCTION {0}_before() RETURNS trigger LANGUAGE plpgsql AS $$BEGIN RETURN NEW; END$$; " +
        "CREATE TRIGGER before_row BEFORE INSERT ON {0} FOR EACH ROW EXECUTE FUNCTION {0}_before();", DisplayName = "before_trigger")]
    [DataRow("ALTER TABLE {0} ADD COLUMN stamp timestamptz DEFAULT clock_timestamp();", DisplayName = "volatile_default")]
    public async Task SomeTablesReceiveBufferedRowsAtOnce(string setup)
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            await ExecuteAsync(connection, string.Format(CultureInfo.InvariantCulture, setup, table), token);
            Assert.AreEqual("1500|1500|True|1501", await ScalarAsync<string>(connection,
                $"SELECT datatype.writer_insert_buffered('{table}'::regclass::oid, 1500)", token));
            await ExecuteAsync(connection, $"DROP FUNCTION IF EXISTS {table}_before() CASCADE", token);
        });

    /// <summary>
    /// A unique violation among buffered rows is raised when the batch is written, here as the writer is disposed,
    /// and leaves the table unchanged.
    /// </summary>
    [TestMethod]
    public async Task BufferedUniqueViolationsAreRaisedWhenWritten()
        => await WithTableAsync("id integer PRIMARY KEY, name text", async (connection, table, token) =>
        {
            PostgresException duplicate = await Assert.ThrowsExactlyAsync<PostgresException>(() =>
                ExecuteAsync(connection, $"SELECT datatype.writer_buffer_duplicate('{table}'::regclass::oid)", token));
            Assert.AreEqual(PostgresErrorCodes.UniqueViolation, duplicate.SqlState);
            Assert.AreEqual(0L, await ScalarAsync<long>(connection, $"SELECT count(*) FROM {table}", token));
        });

    /// <summary>
    /// A row whose enum and enum-array columns have a type the extension does not declare can be found, written back
    /// unchanged and deleted, and a C# row trigger receives and returns it.
    /// </summary>
    [TestMethod]
    public Task RowsKeepUndeclaredEnumsExactly()
        => PostgresFixture.Cluster.RunInTransactionAsync(nameof(RowsKeepUndeclaredEnumsExactly), async (connection, _, token) =>
        {
            // The trigger records each row in a table other tests read, so everything here rolls back.
            string table = "tests.undeclared_enum_" + Guid.NewGuid().ToString("N");
            await ExecuteAsync(connection, $$"""
                CREATE TYPE {{table}}_mood AS ENUM ('happy', 'sad');
                CREATE TABLE {{table}}(id integer PRIMARY KEY, value integer, note text, mood {{table}}_mood, moods {{table}}_mood[]);
                CREATE TRIGGER observe BEFORE INSERT OR UPDATE ON {{table}} FOR EACH ROW
                    EXECUTE FUNCTION trigger_values.trigger_action('observe');
                INSERT INTO {{table}} VALUES (1, 10, 'original', 'happy', '{sad,happy}'), (2, 20, 'gone', 'sad', NULL);
                """, token);
            Assert.AreEqual("1|True|True", await ScalarAsync<string>(connection,
                $"SELECT datatype.writer_rewrite_found_row('{table}'::regclass::oid)", token));
            Assert.AreEqual("1|changed|happy|{sad,happy}", await ScalarAsync<string>(connection,
                $"SELECT string_agg(id || '|' || note || '|' || mood || '|' || moods::text, ';') FROM {table}", token));
        }, context.CancellationToken);

    /// <summary>
    /// A SQL_ASCII database stores text bytes that are not valid UTF-8. A row holding them is found by key and as a
    /// conflict, written back and copied with its exact bytes, as pglogical applies it. Reading such text as a managed
    /// string fails with PostgreSQL's 22021, and the session keeps working.
    /// </summary>
    [TestMethod]
    public async Task SqlAsciiTextThatIsNotUtf8KeepsItsBytes()
    {
        CancellationToken token = context.CancellationToken;
        string database = "writer_sql_ascii_" + Guid.NewGuid().ToString("N");
        await using NpgsqlConnection administrator = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        await ExecuteAsync(administrator,
            $"CREATE DATABASE {database} TEMPLATE template0 ENCODING 'SQL_ASCII' LC_COLLATE 'C' LC_CTYPE 'C'", token);
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(administrator.ConnectionString) { Database = database, Pooling = false };
            await using var connection = new NpgsqlConnection(builder.ConnectionString);
            await connection.OpenAsync(token);
            await ExecuteAsync(connection, """
                CREATE SCHEMA datatype;
                CREATE EXTENSION ankus_test WITH SCHEMA datatype;
                CREATE TABLE t (id integer PRIMARY KEY, name text, code varchar(10), label char(6), doc jsonb, tags text[], note text);
                INSERT INTO t VALUES
                    (1, convert_from('\x636166e9206c6f63616c', 'SQL_ASCII'), convert_from('\xe9e9', 'SQL_ASCII'),
                        convert_from('\xe961', 'SQL_ASCII'), convert_from('\x7b226b223a2022e9227d', 'SQL_ASCII')::jsonb,
                        ARRAY[convert_from('\xe9', 'SQL_ASCII'), 'ok'], 'note'),
                    (2, 'two', 'b', 'c', '{}', '{}', 'kept');
                """, token);
            const string Bytes = """
                SELECT string_agg(concat_ws('|', id, encode(convert_to(name, 'SQL_ASCII'), 'hex'),
                    encode(convert_to(code, 'SQL_ASCII'), 'hex'), encode(convert_to(label::text, 'SQL_ASCII'), 'hex'),
                    encode(convert_to(doc::text, 'SQL_ASCII'), 'hex'), encode(convert_to(tags::text, 'SQL_ASCII'), 'hex'), note),
                    ';' ORDER BY id) FROM t
                """;
            const string Second = "2|74776f|62|63|7b7d|7b7d|kept";
            Assert.AreEqual("1|636166e9206c6f63616c|e9e9|e961|7b226b223a2022e9227d|7be92c6f6b7d|note;" + Second,
                await ScalarAsync<string>(connection, Bytes, token));
            Assert.AreEqual("1|1|22021|True|True|1|22021|22021", await ScalarAsync<string>(connection,
                "SELECT datatype.writer_keeps_unconverted_text('t'::regclass::oid)", token));
            Assert.AreEqual("1|636166e9206c6f63616c|e9e9|e961|7b226b223a2022e9227d|7be92c6f6b7d|changed;" + Second,
                await ScalarAsync<string>(connection, Bytes, token));
            // The same bytes in a text[] read through SPI as string[] fail with 22021 too, as pgrx 0.20's audit checks.
            Assert.AreEqual("22021|42", await ScalarAsync<string>(connection, "SELECT datatype.sql_ascii_array_as_strings()", token));
            Assert.AreEqual(connection.ProcessID, await ScalarAsync<int>(connection, "SELECT pg_catalog.pg_backend_pid()", token));
        }
        finally
        {
            await ExecuteAsync(administrator, $"DROP DATABASE {database} WITH (FORCE)", CancellationToken.None);
        }
    }

    /// <summary>
    /// A SQL_ASCII database also stores column names whose bytes are not valid UTF-8. Each such byte reads as an
    /// unpaired low surrogate, so the row is found and written back by that name, a query reports the same name, and
    /// an anonymous record built with it reaches PostgreSQL with the original bytes, including bytes that would read
    /// as an escape.
    /// </summary>
    [TestMethod]
    public async Task SqlAsciiColumnNamesThatAreNotUtf8KeepTheirBytes()
    {
        CancellationToken token = context.CancellationToken;
        string database = "writer_sql_ascii_names_" + Guid.NewGuid().ToString("N");
        await using NpgsqlConnection administrator = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        await ExecuteAsync(administrator,
            $"CREATE DATABASE {database} TEMPLATE template0 ENCODING 'SQL_ASCII' LC_COLLATE 'C' LC_CTYPE 'C'", token);
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(administrator.ConnectionString) { Database = database, Pooling = false };
            await using var connection = new NpgsqlConnection(builder.ConnectionString);
            await connection.OpenAsync(token);
            await ExecuteAsync(connection, """
                CREATE SCHEMA datatype;
                CREATE EXTENSION ankus_test WITH SCHEMA datatype;
                DO $$ BEGIN
                    EXECUTE format('CREATE TABLE n (id integer PRIMARY KEY, %I text)', convert_from('\x636166e9edb280', 'SQL_ASCII'));
                END $$;
                INSERT INTO n VALUES (1, 'value'), (2, 'kept');
                """, token);
            Assert.AreEqual("006300610066dce9dceddcb2dc80|True|True|7b22636166e9edb280223a357d", await ScalarAsync<string>(connection,
                "SELECT datatype.writer_keeps_unconverted_names('n'::regclass::oid)", token));
            Assert.AreEqual("636166e9edb280", await ScalarAsync<string>(connection,
                "SELECT encode(convert_to(attname::text, 'SQL_ASCII'), 'hex') FROM pg_attribute WHERE attrelid = 'n'::regclass AND attnum = 2",
                token));
            Assert.AreEqual("1|renamed;2|kept", await ScalarAsync<string>(connection,
                "SELECT string_agg(id || '|' || v, ';' ORDER BY id) FROM n AS x(id, v)", token));
            Assert.AreEqual(connection.ProcessID, await ScalarAsync<int>(connection, "SELECT pg_catalog.pg_backend_pid()", token));
        }
        finally
        {
            await ExecuteAsync(administrator, $"DROP DATABASE {database} WITH (FORCE)", CancellationToken.None);
        }
    }

    private async Task WithTableAsync(string columns, Func<NpgsqlConnection, string, CancellationToken, Task> test)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        string table = "tests.writer_" + Guid.NewGuid().ToString("N");
        await ExecuteAsync(connection, $"CREATE TABLE {table}({columns})", token);
        try
        {
            await test(connection, table, token);
        }
        finally
        {
            await ExecuteAsync(connection, $"DROP TABLE {table}", token);
        }
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        return Assert.IsInstanceOfType<T>(await command.ExecuteScalarAsync(token));
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql, CancellationToken token)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(token);
    }
}

using System.Globalization;
using System.Net.Sockets;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

public sealed partial class PgLogTests
{
    /// <summary>
    /// Literal severity helpers retain PostgreSQL's wire severity, default SQLSTATE and client/server routing.
    /// </summary>
    /// <param name="level">The selected helper.</param>
    /// <param name="severity">The independently expected server severity.</param>
    /// <param name="state">The independently expected default SQLSTATE.</param>
    [TestMethod]
    [DataRow(0, "DEBUG", "00000")]
    [DataRow(1, "DEBUG", "00000")]
    [DataRow(2, "DEBUG", "00000")]
    [DataRow(3, "DEBUG", "00000")]
    [DataRow(4, "DEBUG", "00000")]
    [DataRow(5, "LOG", "00000")]
    [DataRow(6, "LOG", "00000")]
    [DataRow(7, "INFO", "00000")]
    [DataRow(8, "NOTICE", "00000")]
    [DataRow(9, "WARNING", "01000")]
    public Task SeverityHelpersUsePostgresRouting(int level, string severity, string state)
        => PostgresFixture.Cluster.RunInTransactionAsync(nameof(SeverityHelpersUsePostgresRouting),
            async (connection, transaction, token) =>
            {
                int backend = connection.ProcessID;
                await using var command = new NpgsqlCommand("SET LOCAL client_min_messages = debug5; SET LOCAL log_min_messages = debug5",
                    connection, transaction);
                await command.ExecuteNonQueryAsync(token);
                var notices = new List<PostgresNotice>();
                connection.Notice += (_, args) => notices.Add(args.Notice);
                string marker = "helper literal %s %n café 🐘 " + Guid.NewGuid().ToString("N");
                command.CommandText = "SELECT datatype.log_helper($1, $2)";
                command.Parameters.AddWithValue(level);
                command.Parameters.AddWithValue(marker);
                Assert.AreEqual(42, await command.ExecuteScalarAsync(token));
                PostgresNotice[] matching = [.. notices.Where(notice => notice.MessageText == marker)];
                Assert.HasCount(level == 6 ? 0 : 1, matching);
                if (level != 6)
                {
                    Assert.AreEqual(severity, matching[0].InvariantSeverity);
                    Assert.AreEqual(state, matching[0].SqlState);
                }

                Assert.Contains(severity + ":  " + marker, PostgresFixture.Cluster.ReadServerLog());
                Assert.AreEqual(backend, connection.ProcessID);
            }, context.CancellationToken);

    /// <summary>
    /// <c>WarningClientOnly</c> reaches the client as a WARNING and never the server log, as pgrx 0.20.1's
    /// <c>WARNING_CLIENT_ONLY</c> does; PostgreSQL 13, which lacks the level, rejects it instead of reporting another.
    /// </summary>
    [TestMethod]
    public async Task ClientOnlyWarningsSkipTheServerLog()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        var notices = new List<PostgresNotice>();
        connection.Notice += (_, args) => notices.Add(args.Notice);
        string marker = "client only warning " + Guid.NewGuid().ToString("N");
        // The server log would record an ordinary WARNING at any setting down to debug5.
        await using var command = new NpgsqlCommand("SET log_min_messages = debug5", connection);
        await command.ExecuteNonQueryAsync(token);
        command.CommandText = "SELECT datatype.log_message(13, $1)";
        command.Parameters.AddWithValue(marker);
        if (PostgresFixture.Cluster.Installation.Version.Major < 14)
        {
            PostgresException rejected = await Assert.ThrowsExactlyAsync<PostgresException>(() => command.ExecuteScalarAsync(token));
            Assert.Contains("WarningClientOnly requires PostgreSQL 14 or later.", rejected.MessageText);
            Assert.IsEmpty(notices);
            return;
        }

        Assert.AreEqual(42, await command.ExecuteScalarAsync(token));
        PostgresNotice notice = Assert.ContainsSingle(notices.Where(notice => notice.MessageText == marker));
        Assert.AreEqual("WARNING", notice.InvariantSeverity);
        Assert.AreEqual("01000", notice.SqlState);
        Assert.DoesNotContain(marker, PostgresFixture.Cluster.ReadServerLog());
    }

    /// <summary>
    /// <c>FatalClientOnly</c> unwinds managed code and ends the session with a FATAL that only the client sees, on
    /// PostgreSQL 19, the first major with <c>FATAL_CLIENT_ONLY</c>; earlier majors reject it with an ordinary error.
    /// </summary>
    [TestMethod]
    public async Task ClientOnlyFatalsEndTheSessionWithoutServerLog()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        string marker = "client only fatal " + Guid.NewGuid().ToString("N");
        await using var command = new NpgsqlCommand("SELECT datatype.log_message(14, $1)", connection);
        command.Parameters.AddWithValue(marker);
        if (PostgresFixture.Cluster.Installation.Version.Major < 19)
        {
            PostgresException error = await Assert.ThrowsExactlyAsync<PostgresException>(() => command.ExecuteScalarAsync(token));
            Assert.AreEqual("ERROR", error.InvariantSeverity);
            Assert.Contains("FatalClientOnly requires PostgreSQL 19 or later.", error.MessageText);
            command.CommandText = "SELECT 42";
            command.Parameters.Clear();
            Assert.AreEqual(42, await command.ExecuteScalarAsync(token));
            return;
        }

        NpgsqlException failure = await Assert.ThrowsAsync<NpgsqlException>(() => command.ExecuteScalarAsync(token));
        if (failure is PostgresException fatal)
        {
            Assert.AreEqual("FATAL", fatal.InvariantSeverity);
            Assert.AreEqual(marker, fatal.MessageText);
        }
        else
        {
            // PostgreSQL has already flushed FATAL, but Windows can reset the closing socket before it is read.
            Assert.IsTrue(OperatingSystem.IsWindows());
            IOException transport = Assert.IsInstanceOfType<IOException>(failure.InnerException);
            SocketException socket = Assert.IsInstanceOfType<SocketException>(transport.InnerException);
            Assert.AreEqual(SocketError.ConnectionReset, socket.SocketErrorCode);
        }

        Assert.AreEqual(System.Data.ConnectionState.Closed, connection.State);
        Assert.DoesNotContain(marker, PostgresFixture.Cluster.ReadServerLog());
    }

    /// <summary>
    /// Catchable helper errors preserve default and optional fields, while unhandled errors unwind through the native boundary.
    /// </summary>
    /// <param name="structured">Whether the catchable error contains detail and hint fields.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ErrorHelpersPreserveDiagnosticsAndRecovery(bool structured)
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        var settings = new NpgsqlConnectionStringBuilder(connection.ConnectionString);
        // Npgsql closes class XX connections before ReadyForQuery. PostgreSQL's
        // own client proves the default-code ERROR and recovery in one backend.
        ProcessResult result = await ProcessRunner.RunCheckedAsync(PostgresFixture.Cluster.Installation.PsqlPath,
            ["-X", "-q", "-A", "-t", "-w", "-v", "ON_ERROR_STOP=0", "-v", "VERBOSITY=verbose",
                "-c", "SELECT pg_backend_pid()",
                "-c", $"SELECT datatype.log_catch_helper_error({(structured ? "true" : "false")})",
                "-c", "CREATE TEMP TABLE helper_rollback(value int)",
                "-c", "BEGIN; INSERT INTO helper_rollback VALUES (99)",
                "-c", "SELECT datatype.log_helper(10, 'unhandled helper error')",
                "-c", "ROLLBACK",
                "-c", "SELECT count(*) FROM helper_rollback",
                "-c", "SELECT 42", "-c", "SELECT pg_backend_pid()"],
            new Dictionary<string, string?>
            {
                ["PGHOST"] = settings.Host,
                ["PGPORT"] = settings.Port.ToString(CultureInfo.InvariantCulture),
                ["PGUSER"] = settings.Username,
                ["PGDATABASE"] = settings.Database,
                ["PGPASSWORD"] = settings.Password,
                ["PGAPPNAME"] = nameof(ErrorHelpersPreserveDiagnosticsAndRecovery),
            }, token);
        string[] lines = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.HasCount(5, lines);
        Assert.IsGreaterThan(0, int.Parse(lines[0], CultureInfo.InvariantCulture));
        Assert.AreEqual(lines[0], lines[^1]);
        Assert.AreSequenceEqual<string>([structured ? "XX000|helper error|detail|hint|42" : "XX000|helper error|||42", "0", "42"], lines[1..^1]);
        Assert.Contains("ERROR:  XX000: unhandled helper error", result.StandardError);
    }

    /// <summary>
    /// An ERROR that an error context callback raises while PostgreSQL formats a NOTICE returns to managed code as a
    /// catchable <c>PgException</c>, so finally blocks run and the backend stays usable, as pgrx 0.20.1 catches an ERROR
    /// raised while reporting a lower level.
    /// </summary>
    [TestMethod]
    public async Task ErrorsRaisedWhileReportingANoticeAreCaught()
    {
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand("SET client_min_messages = notice", connection);
        await command.ExecuteNonQueryAsync(token);
        command.CommandText = "SELECT tests.report_under_raising_context('SELECT datatype.notice_under_raising_context()')";
        Assert.AreEqual("22000:context callback failed while reporting|True|42", await command.ExecuteScalarAsync(token));
        command.CommandText = "SELECT 42";
        Assert.AreEqual(42, await command.ExecuteScalarAsync(token));
    }

    /// <summary>
    /// The message domain of a reported ERROR is freed when PostgreSQL discards the error, as pgrx 0.20.1 frees it with
    /// ErrorContext: twenty thousand caught ERRORs that carry a domain leave the backend's memory where it was.
    /// </summary>
    [TestMethod]
    public async Task ReportedDomainsAreFreedWithTheirErrors()
    {
        const string Loop = """
            DO $$
            BEGIN
                FOR i IN 1..{0} LOOP
                    BEGIN
                        PERFORM datatype.raise_domain();
                    EXCEPTION WHEN internal_error THEN NULL;
                    END;
                END LOOP;
            END $$
            """;
        CancellationToken token = context.CancellationToken;
        await using NpgsqlConnection connection = await PostgresFixture.Cluster.OpenConnectionAsync(token);
        await using var command = new NpgsqlCommand(string.Format(CultureInfo.InvariantCulture, Loop, 2000), connection);
        await command.ExecuteNonQueryAsync(token);
        command.CommandText = "SELECT tests.top_memory_bytes()";
        long before = Assert.IsInstanceOfType<long>(await command.ExecuteScalarAsync(token));
        command.CommandText = string.Format(CultureInfo.InvariantCulture, Loop, 20000);
        await command.ExecuteNonQueryAsync(token);
        command.CommandText = "SELECT tests.top_memory_bytes()";
        long after = Assert.IsInstanceOfType<long>(await command.ExecuteScalarAsync(token));
        // A copy kept per error would add at least a chunk each, over 600 KB for twenty thousand.
        Assert.IsLessThan(256 * 1024, after - before, $"{before} -> {after}");
    }
}

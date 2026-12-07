using System.Diagnostics;
using System.Text;

namespace Ankus.PgConfig.Tests;

/// <summary>
/// Verifies which of the logging collector's text a failed start reports, and when the report waits for it.
/// </summary>
/// <param name="context">The current test context.</param>
[TestClass]
public sealed class PostgresCollectorLogTests(TestContext context)
{
    /// <summary>
    /// The postmaster's stderr when the collector takes over its output.
    /// </summary>
    private const string Redirected = "LOG:  redirecting log output to logging collector process\n" +
        "HINT:  Future log output will appear in directory \"log\".\n";

    /// <summary>
    /// The collector's text for a start that lost its port.
    /// </summary>
    private const string BindFailure = "FATAL:  could not create any TCP/IP sockets\nLOG:  database system is shut down\n";

    /// <summary>
    /// Contains only files created by this test instance.
    /// </summary>
    private readonly string _root = Directory.CreateTempSubdirectory("ankus-collector-log-").FullName;

    /// <summary>
    /// Removes only the test's owned files.
    /// </summary>
    [TestCleanup]
    public void Cleanup() => Directory.Delete(_root, recursive: true);

    /// <summary>
    /// A day-named file the collector appends to across starts gives only this start's text.
    /// </summary>
    [TestMethod]
    public async Task ReportsOnlyTextAddedAfterTheSnapshot()
    {
        string log = Collector("stderr log/postgresql-Mon.log\n", "postgresql-Mon.log", "LOG:  earlier server\n");
        PostgresCollectorLog collector = PostgresCollectorLog.Capture(_root, Native());
        await File.AppendAllTextAsync(Native(), Redirected, context.CancellationToken);
        await File.AppendAllTextAsync(log, BindFailure, context.CancellationToken);
        string report = await collector.ReadAsync(TimeSpan.FromSeconds(30), context.CancellationToken);
        Assert.AreEqual($"PostgreSQL's logging collector wrote to {log}:\n{BindFailure}", report);
    }

    /// <summary>
    /// The collector's process can list its new file after the postmaster has exited, and the report waits for it.
    /// </summary>
    [TestMethod]
    public async Task WaitsForTheCollectorToListItsFile()
    {
        Collector("stderr log/postgresql-1.log\n", "postgresql-1.log", BindFailure);
        PostgresCollectorLog collector = PostgresCollectorLog.Capture(_root, Native());
        await File.AppendAllTextAsync(Native(), Redirected, context.CancellationToken);
        string log = Path.Join(_root, "log", "postgresql-2.log");
        await File.WriteAllTextAsync(log, BindFailure, context.CancellationToken);
        Task<string> report = collector.ReadAsync(TimeSpan.FromSeconds(30), context.CancellationToken);
        await Task.Delay(300, context.CancellationToken);
        Assert.IsFalse(report.IsCompleted);
        await File.WriteAllTextAsync(Path.Join(_root, "current_logfiles"), "stderr log/postgresql-2.log\n", context.CancellationToken);
        Assert.AreEqual($"PostgreSQL's logging collector wrote to {log}:\n{BindFailure}", await report);
    }

    /// <summary>
    /// A start that failed before the collector took over reports nothing more, and returns without waiting.
    /// </summary>
    [TestMethod]
    public async Task ReturnsAtOnceWhenTheCollectorNeverStarted()
    {
        Collector("stderr log/postgresql-1.log\n", "postgresql-1.log", "LOG:  earlier server\n");
        PostgresCollectorLog collector = PostgresCollectorLog.Capture(_root, Native());
        await File.AppendAllTextAsync(Native(), "FATAL:  lock file \"postmaster.pid\" already exists\n", context.CancellationToken);
        long started = Stopwatch.GetTimestamp();
        Assert.IsEmpty(await collector.ReadAsync(TimeSpan.FromHours(1), context.CancellationToken));
        Assert.IsLessThan(TimeSpan.FromMinutes(1), Stopwatch.GetElapsedTime(started));
    }

    /// <summary>
    /// A stderr redirect from an earlier start does not make a later start wait.
    /// </summary>
    [TestMethod]
    public async Task EarlierRedirectsDoNotWait()
    {
        await File.WriteAllTextAsync(Native(), Redirected, context.CancellationToken);
        PostgresCollectorLog collector = PostgresCollectorLog.Capture(_root, Native());
        await File.AppendAllTextAsync(Native(), "FATAL:  data directory has invalid permissions\n", context.CancellationToken);
        Assert.IsEmpty(await collector.ReadAsync(TimeSpan.FromHours(1), context.CancellationToken)
            .WaitAsync(TimeSpan.FromMinutes(1), context.CancellationToken));
    }

    /// <summary>
    /// Text that never reaches the postmaster's last message is reported once it stops changing, and a collector that
    /// never lists a file ends the wait at the timeout.
    /// </summary>
    [TestMethod]
    public async Task SettledTextAndTimeoutsEndTheWait()
    {
        string log = Collector("stderr log/postgresql-1.log\n", "postgresql-1.log", string.Empty);
        PostgresCollectorLog collector = PostgresCollectorLog.Capture(_root, Native());
        await File.AppendAllTextAsync(Native(), Redirected, context.CancellationToken);
        await File.AppendAllTextAsync(log, "FATAL:  could not create any TCP/IP sockets\n", context.CancellationToken);
        Assert.AreEqual($"PostgreSQL's logging collector wrote to {log}:\nFATAL:  could not create any TCP/IP sockets\n",
            await collector.ReadAsync(TimeSpan.FromHours(1), context.CancellationToken).WaitAsync(TimeSpan.FromMinutes(1), context.CancellationToken));
        File.Delete(Path.Join(_root, "current_logfiles"));
        PostgresCollectorLog silent = PostgresCollectorLog.Capture(_root, Native());
        await File.AppendAllTextAsync(Native(), Redirected, context.CancellationToken);
        Assert.IsEmpty(await silent.ReadAsync(TimeSpan.FromMilliseconds(300), context.CancellationToken));
    }

    /// <summary>
    /// The stderr file is chosen over csvlog and jsonlog, another destination is read when it is the only one, and a
    /// log directory outside the data directory is used as listed.
    /// </summary>
    [TestMethod]
    public async Task ChoosesTheStderrFileAndReadsOtherDestinationsAlone()
    {
        string outside = Directory.CreateDirectory(Path.Join(_root, "outside")).FullName;
        string stderr = Path.Join(outside, "postgresql.log");
        string csv = Path.Join(outside, "postgresql.csv");
        await File.WriteAllTextAsync(Native(), Redirected, context.CancellationToken);
        await File.WriteAllTextAsync(stderr, BindFailure, context.CancellationToken);
        await File.WriteAllTextAsync(csv, "2026-12-07,\"FATAL\",\"could not create any TCP/IP sockets\"\n", context.CancellationToken);
        string data = Directory.CreateDirectory(Path.Join(_root, "data")).FullName;
        string current = Path.Join(data, "current_logfiles");
        var collector = new PostgresCollectorLog(data, Native(), 0, []);
        await File.WriteAllTextAsync(current, $"csvlog {csv}\r\nstderr {stderr}\r\n", context.CancellationToken);
        Assert.AreEqual($"PostgreSQL's logging collector wrote to {stderr}:\n{BindFailure}",
            await collector.ReadAsync(TimeSpan.FromSeconds(30), context.CancellationToken));
        await File.WriteAllTextAsync(current, $"csvlog {csv}\n", context.CancellationToken);
        Assert.StartsWith($"PostgreSQL's logging collector wrote to {csv}:\n2026-12-07,\"FATAL\"",
            await collector.ReadAsync(TimeSpan.FromMilliseconds(300), context.CancellationToken));
    }

    /// <summary>
    /// A file the snapshot never saw, and one that rotation emptied, give at most the bounded number of whole last
    /// lines, ending with this start's text.
    /// </summary>
    [TestMethod]
    public async Task BoundsFilesTheSnapshotNeverSaw()
    {
        var earlier = new StringBuilder();
        for (int line = 0; earlier.Length < 4 * PostgresCollectorLog.MaximumLength; line++)
        {
            earlier.Append("LOG:  earlier line ").Append(line).Append('\n');
        }

        string log = Collector("stderr log/postgresql-Mon.log\n", "postgresql-Mon.log", earlier.ToString());
        await File.WriteAllTextAsync(Native(), Redirected, context.CancellationToken);
        await File.AppendAllTextAsync(log, BindFailure, context.CancellationToken);
        string report = await new PostgresCollectorLog(_root, Native(), 0, []).ReadAsync(TimeSpan.FromSeconds(30), context.CancellationToken);
        string text = report[(report.IndexOf('\n', StringComparison.Ordinal) + 1)..];
        Assert.IsLessThanOrEqualTo(PostgresCollectorLog.MaximumLength, Encoding.UTF8.GetByteCount(text));
        Assert.StartsWith("LOG:  earlier line ", text);
        Assert.EndsWith(BindFailure, text);
        var truncated = new PostgresCollectorLog(_root, Native(), 0, new() { [log] = new FileInfo(log).Length + 1 });
        await File.WriteAllTextAsync(log, BindFailure, context.CancellationToken);
        Assert.AreEqual($"PostgreSQL's logging collector wrote to {log}:\n{BindFailure}",
            await truncated.ReadAsync(TimeSpan.FromSeconds(30), context.CancellationToken));
    }

    /// <summary>
    /// Writes <c>current_logfiles</c> and one collector file under the data directory's <c>log</c> folder.
    /// </summary>
    /// <param name="current">The text of <c>current_logfiles</c>.</param>
    /// <param name="name">The collector file's name.</param>
    /// <param name="text">The collector file's text.</param>
    /// <returns>The collector file's full path.</returns>
    private string Collector(string current, string name, string text)
    {
        string log = Path.Join(Directory.CreateDirectory(Path.Join(_root, "log")).FullName, name);
        File.WriteAllText(log, text);
        File.WriteAllText(Path.Join(_root, "current_logfiles"), current);
        return Path.GetFullPath(log);
    }

    /// <summary>
    /// Gets the file that stands for pg_ctl's stderr file, outside the data directory as in a cluster.
    /// </summary>
    /// <returns>The path.</returns>
    private string Native() => Path.Join(_root, "pg18.log.stderr.log");
}

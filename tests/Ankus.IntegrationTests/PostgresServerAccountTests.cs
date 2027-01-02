using System.Globalization;
using Ankus.Testing;
using Microsoft.Win32.SafeHandles;

namespace Ankus.IntegrationTests;

/// <summary>
/// Cancels commands that another account runs through <c>sudo</c>, and checks that none of them, or of the processes
/// they start, outlives its cancellation. <c>sudo</c> cannot relay <c>SIGKILL</c>, so a command whose <c>sudo</c> alone
/// is killed goes on running.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class PostgresServerAccountTests(TestContext context)
{
    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(1);

    /// <summary>
    /// A write of a file that is a FIFO no process reads holds <c>tee</c>, which the account runs, until the write is
    /// canceled, and the cancellation ends <c>tee</c>.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public async Task CanceledWritesEndTheirCommand()
    {
        CancellationToken token = context.CancellationToken;
        PostgresServerAccount account = PostgresServerAccount.Create(IntegrationEnvironment.RequireRunAsAccount());
        string directory = await CreateFifoAsync(token);
        string fifo = Path.Join(directory, "held");
        try
        {
            using var canceling = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task writing = account.WriteFileAsync(fifo, "held\n", canceling.Token);
            await WaitForCommandAsync(fifo, writing, token);
            await canceling.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => writing.WaitAsync(s_limit, token));
            await AssertEndedAsync(fifo, FileAccess.Read, token);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// A tool that reads a FIFO no process writes waits, as the account runs it, until its run is canceled, and the
    /// cancellation ends the tool.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public async Task CanceledToolsEnd()
    {
        CancellationToken token = context.CancellationToken;
        PostgresServerAccount account = PostgresServerAccount.Create(IntegrationEnvironment.RequireRunAsAccount());
        string directory = await CreateFifoAsync(token);
        string fifo = Path.Join(directory, "held");
        try
        {
            using var canceling = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task reading = account.RunAsync("/bin/cat", [fifo], new Dictionary<string, string?>(), canceling.Token);
            await WaitForCommandAsync(fifo, reading, token);
            await canceling.CancelAsync();
            await Assert.ThrowsAsync<OperationCanceledException>(() => reading.WaitAsync(s_limit, token));
            await AssertEndedAsync(fifo, FileAccess.Write, token);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// A command that keeps starting processes while its run is canceled leaves none of them running, for this account
    /// and another. Each process holds the run's output open, so one that the command started after the process table
    /// was read and before the command was killed held the canceled run until it exited. The process that
    /// <c>pg_basebackup</c> starts to stream the log held a canceled backup that way until its server stopped.
    /// </summary>
    /// <param name="otherAccount">Whether another account runs the command.</param>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    [DataRow(false, DisplayName = "this account")]
    [DataRow(true, DisplayName = "another account")]
    public async Task CanceledCommandsEndWhatTheyStartMeanwhile(bool otherAccount)
    {
        CancellationToken token = context.CancellationToken;
        PostgresServerAccount account = PostgresServerAccount.Create(otherAccount ? IntegrationEnvironment.RequireRunAsAccount() : null);
        // A duration of its own marks the test's processes, which sleep well past the wait for the canceled run.
        string sleep = "sleep " + (90 + (Random.Shared.Next(1, 1000) / 1000.0)).ToString("0.000", CultureInfo.InvariantCulture);
        using var canceling = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task running = account.RunAsync("/bin/sh", ["-c", $"while :; do {sleep} & sleep 0.001; done"], new Dictionary<string, string?>(),
            canceling.Token);
        await WaitForCommandAsync(sleep, running, token);
        await canceling.CancelAsync();
        await Assert.ThrowsAsync<OperationCanceledException>(() => running.WaitAsync(TimeSpan.FromSeconds(30), token));
        string[] left = await FindCommandsAsync(sleep, token);
        Assert.IsEmpty(left, $"Processes the canceled command started are still running:\n{string.Join('\n', left)}");
    }

    /// <summary>
    /// Creates a FIFO that another account may open to read or write, in a directory it may search.
    /// </summary>
    /// <returns>The directory, whose FIFO is named <c>held</c>.</returns>
    private static async Task<string> CreateFifoAsync(CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The tests' FIFOs need Linux or macOS.");
        }

        DirectoryInfo directory = IntegrationEnvironment.CreateSharedTemporaryDirectory("ankus-fifo-");
        directory.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        string[] arguments = ["-m", "666", Path.Join(directory.FullName, "held")];
        ProcessResult made = await ProcessRunner.RunAsync("mkfifo", arguments, new Dictionary<string, string?>(), token);
        made.EnsureSuccess("mkfifo", arguments);
        return directory.FullName;
    }

    /// <summary>
    /// Waits until a process that does not run as root has the FIFO, or another marker, on its command line.
    /// </summary>
    private static async Task WaitForCommandAsync(string fifo, Task running, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(s_limit);
        while ((await FindCommandsAsync(fifo, limit.Token)).Length == 0)
        {
            Assert.IsFalse(running.IsCompleted, "The command finished before it opened the FIFO.");
            await Task.Delay(20, limit.Token);
        }
    }

    /// <summary>
    /// Asserts that no process that does not run as root has the FIFO on its command line, and lets one that does
    /// finish by opening the FIFO's other end.
    /// </summary>
    private static async Task AssertEndedAsync(string fifo, FileAccess otherEnd, CancellationToken token)
    {
        string[] left = await FindCommandsAsync(fifo, token);
        if (left.Length > 0)
        {
            using SafeFileHandle handle = File.OpenHandle(fifo, FileMode.Open, otherEnd);
        }

        Assert.IsEmpty(left, $"The canceled command is still running:\n{string.Join('\n', left)}");
    }

    /// <summary>
    /// Lists the processes that do not run as root and have the FIFO, or another marker, on their command line.
    /// </summary>
    private static async Task<string[]> FindCommandsAsync(string fifo, CancellationToken token)
    {
        string[] arguments = ["-A", "-ww", "-o", "uid=", "-o", "args="];
        ProcessResult listing = await ProcessRunner.RunAsync("ps", arguments, new Dictionary<string, string?>(), token);
        listing.EnsureSuccess("ps", arguments);
        return
        [
            .. listing.StandardOutput.Split('\n')
                .Select(static line => line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries))
                .Where(fields => fields.Length == 2 && long.Parse(fields[0], CultureInfo.InvariantCulture) != 0 &&
                    fields[1].Contains(fifo, StringComparison.Ordinal))
                .Select(static fields => fields[1]),
        ];
    }
}

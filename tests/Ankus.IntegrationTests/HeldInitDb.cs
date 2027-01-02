using Ankus.PgConfig;
using Ankus.Testing;

namespace Ankus.IntegrationTests;

/// <summary>
/// Settings whose <c>initdb</c> holds its single-user <c>postgres</c> on a gate once that process has created its
/// shared memory, with a data directory base of its own and a clock that the test expires.
/// </summary>
/// <remarks>
/// <c>initdb</c> reads its input files from the directory that <see cref="PostgresTestClusterOptions.SharedDirectory"/>
/// names, and runs <c>system_views.sql</c> in a single-user <c>postgres</c>. A copy of the installation's files whose
/// <c>system_views.sql</c> ends by reading the gate holds that process there.
/// </remarks>
internal sealed class HeldInitDb : IAsyncDisposable
{
    private Task? _operation;

    private HeldInitDb(ConfigurationGate gate, string sharedDirectory, string dataDirectoryBase, string? account)
    {
        Gate = gate;
        SharedDirectory = sharedDirectory;
        DataDirectoryBase = dataDirectoryBase;
        Account = account;
    }

    /// <summary>
    /// Gets the gate that holds <c>initdb</c>'s <c>postgres</c>.
    /// </summary>
    internal ConfigurationGate Gate { get; }

    /// <summary>
    /// Gets the clock that the settings' timeouts use.
    /// </summary>
    internal ManualTimeProvider Clock { get; } = new();

    /// <summary>
    /// Gets the copy of the installation's input files, which <c>initdb -L</c> reads.
    /// </summary>
    internal string SharedDirectory { get; }

    /// <summary>
    /// Gets the directory that holds the data directories of clusters that use the settings.
    /// </summary>
    internal string DataDirectoryBase { get; }

    /// <summary>
    /// Gets the account that runs the servers, or null for this one.
    /// </summary>
    internal string? Account { get; }

    /// <summary>
    /// Copies the installation's input files for <c>initdb</c> with a read of a new gate at the end of
    /// <c>system_views.sql</c>, and creates a data directory base.
    /// </summary>
    /// <param name="installation">The installation whose files are copied.</param>
    /// <param name="account">The account that runs the servers, or null for this one.</param>
    /// <param name="token">Cancels creating the gate.</param>
    /// <returns>The settings' parts, which the caller disposes.</returns>
    internal static async Task<HeldInitDb> CreateAsync(PostgresInstallation installation, string? account, CancellationToken token)
    {
        ConfigurationGate gate = await ConfigurationGate.CreateAsync(token);
        // Another account reads the copy, so others may search the directory and read its files.
        DirectoryInfo shared = IntegrationEnvironment.CreateSharedTemporaryDirectory("ankus-share-");
        if (!OperatingSystem.IsWindows())
        {
            shared.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        }

        foreach (string file in Directory.EnumerateFiles(installation.SharedDirectory))
        {
            File.Copy(file, Path.Join(shared.FullName, Path.GetFileName(file)));
        }

        // Single-user mode, as initdb runs it, ends each statement at a semicolon followed by an empty line.
        await File.AppendAllTextAsync(Path.Join(shared.FullName, "system_views.sql"), "\n\n" + gate.ReadStatement + "\n\n", token);
        string dataDirectoryBase = account is null
            ? Directory.CreateTempSubdirectory("ankus-initdb-").FullName
            : await IntegrationEnvironment.CreateAccountDirectoryAsync(account, token);
        return new HeldInitDb(gate, shared.FullName, dataDirectoryBase, account);
    }

    /// <summary>
    /// Creates cluster settings that use the copied files, the data directory base and the clock.
    /// </summary>
    /// <param name="defaults">The environment's settings, whose installation the copy came from.</param>
    /// <returns>The settings.</returns>
    internal PostgresTestClusterOptions CreateOptions(PostgresTestClusterOptions defaults) => new()
    {
        Installation = defaults.Installation,
        DataDirectoryBase = DataDirectoryBase,
        LogDirectory = defaults.LogDirectory,
        SharedDirectory = SharedDirectory,
        StartupTimeout = TimeSpan.FromSeconds(15),
        PostgreSqlConfiguration = defaults.PostgreSqlConfiguration,
        TimeProvider = Clock,
        RunAs = Account,
    };

    /// <summary>
    /// Records the start or upgrade that runs the held <c>initdb</c>, so that disposal waits for it to finish and
    /// disposes the cluster it returns.
    /// </summary>
    /// <typeparam name="T">The operation's task type.</typeparam>
    /// <param name="operation">The operation.</param>
    /// <returns>The operation.</returns>
    internal T Track<T>(T operation)
        where T : Task
    {
        _operation = operation;
        return operation;
    }

    /// <summary>
    /// Asserts that nothing remains in the data directory base.
    /// </summary>
    /// <param name="token">Cancels listing another account's directory.</param>
    /// <returns>A task completing when the check passes.</returns>
    internal async Task AssertEmptyAsync(CancellationToken token)
    {
        string[] entries;
        if (Account is null)
        {
            entries = Directory.GetFileSystemEntries(DataDirectoryBase);
        }
        else
        {
            string[] arguments = ["-n", "-u", Account, "--", "find", DataDirectoryBase, "-mindepth", "1"];
            ProcessResult listing = await ProcessRunner.RunAsync("sudo", arguments, new Dictionary<string, string?>(), token,
                workingDirectory: "/");
            listing.EnsureSuccess("sudo", arguments);
            entries = listing.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        }

        Assert.IsEmpty(entries, $"{DataDirectoryBase} still holds:\n{string.Join('\n', entries)}");
    }

    /// <summary>
    /// Releases a server that still reads the gate, waits for the tracked operation and disposes its cluster, and
    /// removes the copy and the data directory base.
    /// </summary>
    /// <remarks>
    /// A test that fails while the gate holds <c>initdb</c> leaves its operation running. Deleting the data directory
    /// under that <c>initdb</c> left PostgreSQL 13's single-user <c>postgres</c> waiting for a buffer lock it held
    /// itself as it exited, on Windows, so the operation finishes first. Expiring the clock ends each wait on it.
    /// </remarks>
    /// <returns>A task completing after cleanup.</returns>
    public async ValueTask DisposeAsync()
    {
        await Gate.DisposeAsync();
        if (_operation is not null)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            while (!_operation.IsCompleted && !limit.IsCancellationRequested)
            {
                _ = Clock.Expire();
                await Task.WhenAny(_operation, Task.Delay(20, limit.Token));
            }

            if (_operation is Task<PostgresTestCluster> { IsCompletedSuccessfully: true } finished)
            {
                await finished.Result.DisposeAsync();
            }
        }

        Directory.Delete(SharedDirectory, recursive: true);
        if (Account is null)
        {
            Directory.Delete(DataDirectoryBase, recursive: true);
        }
        else
        {
            await IntegrationEnvironment.DeleteAccountDirectoryAsync(Account, DataDirectoryBase);
        }
    }
}

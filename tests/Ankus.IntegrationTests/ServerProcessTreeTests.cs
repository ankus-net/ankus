using System.Diagnostics;
using System.Globalization;
using Ankus.Testing;

namespace Ankus.IntegrationTests;

/// <summary>
/// Verifies how a start that ends its held server finds the processes to stop. A shell stands in for <c>pg_ctl</c>,
/// and the processes it starts stand in for the server.
/// </summary>
/// <remarks>
/// On macOS a stopped child of the test host keeps .NET 10 from noticing that any other child has exited, which stalls
/// every process the host runs, so the lookup never lists the process that the host started.
/// </remarks>
/// <param name="context">The per-test cancellation context.</param>
[TestClass]
public sealed class ServerProcessTreeTests(TestContext context)
{
    private static readonly TimeSpan s_limit = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The lookup lists the process that the stand-in started and leaves out the stand-in, which is the test host's
    /// child.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public async Task ServersLeaveOutTheProcessThatStartedThem()
    {
        CancellationToken token = context.CancellationToken;
        using Process standIn = StartShell("/bin/sh", "sleep 60 & echo $!; wait");
        int server = await ReadProcessIdAsync(standIn, token);
        try
        {
            Assert.AreSequenceEqual([server], await ServerProcessTree.FindServerAsync(standIn.Id, s_limit).WaitAsync(s_limit, token));
        }
        finally
        {
            await EndAsync(PostgresServerAccount.Current, standIn, server);
        }
    }

    /// <summary>
    /// The lookup waits while the stand-in has started no process, and then lists the one it starts.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public async Task ServersAreListedOnceStarted()
    {
        CancellationToken token = context.CancellationToken;
        using Process standIn = StartShell("/bin/sh", "read line; sleep 60 & echo $!; wait");
        int? server = null;
        try
        {
            Task<int[]> finding = ServerProcessTree.FindServerAsync(standIn.Id, s_limit);
            Task finished = await Task.WhenAny(finding, Task.Delay(TimeSpan.FromMilliseconds(500), token));
            Assert.AreNotSame(finding, finished, "The lookup returned before the stand-in started a process.");
            await standIn.StandardInput.WriteLineAsync();
            await standIn.StandardInput.FlushAsync(token);
            int started = await ReadProcessIdAsync(standIn, token);
            server = started;
            Assert.AreSequenceEqual([started], await finding.WaitAsync(s_limit, token));
        }
        finally
        {
            await EndAsync(PostgresServerAccount.Current, standIn, server);
        }
    }

    /// <summary>
    /// A stand-in that exits without starting a process has no server.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public async Task StandInsThatExitFirstHaveNoServer()
    {
        CancellationToken token = context.CancellationToken;
        using Process standIn = StartShell("/bin/sh", "read line");
        try
        {
            Task<int[]> finding = ServerProcessTree.FindServerAsync(standIn.Id, s_limit);
            standIn.StandardInput.Close();
            Assert.IsEmpty(await finding.WaitAsync(s_limit, token));
        }
        finally
        {
            await EndAsync(PostgresServerAccount.Current, standIn, null);
        }
    }

    /// <summary>
    /// A stand-in that starts no process within the limit fails the lookup with the limit.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public async Task LookupsFailOnceTheLimitPasses()
    {
        CancellationToken token = context.CancellationToken;
        using Process standIn = StartShell("/bin/sh", "read line");
        try
        {
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(
                () => ServerProcessTree.FindServerAsync(standIn.Id, TimeSpan.FromSeconds(1)).WaitAsync(s_limit, token));
            Assert.AreEqual($"pg_ctl process {standIn.Id} did not start the postmaster within 1 seconds.", error.Message);
        }
        finally
        {
            await EndAsync(PostgresServerAccount.Current, standIn, null);
        }
    }

    /// <summary>
    /// Under <c>sudo</c>, whose own processes run as root, the lookup leaves out <c>sudo</c> and the stand-in that runs
    /// as the other account, and lists the stand-in's process.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    public async Task ServersUnderSudoLeaveOutSudoAndTheProcessItRuns()
    {
        CancellationToken token = context.CancellationToken;
        PostgresServerAccount account = PostgresServerAccount.Create(IntegrationEnvironment.RequireRunAsAccount());
        using Process sudo = StartShell("sudo", "sleep 60 & echo $!; wait", ["-n", "-u", account.Name!, "--", "/bin/sh"]);
        int server = await ReadProcessIdAsync(sudo, token);
        try
        {
            Assert.AreSequenceEqual([server], await ServerProcessTree.FindServerAsync(sudo.Id, s_limit).WaitAsync(s_limit, token));
        }
        finally
        {
            await EndAsync(account, sudo, server);
        }
    }

    /// <summary>
    /// Starts a shell script, directly or through a command that runs the shell, with its input and output redirected.
    /// </summary>
    private static Process StartShell(string fileName, string script, string[]? prefix = null)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        string[] arguments = [.. prefix ?? [], "-c", script];
        foreach (string argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        return Process.Start(info) ?? throw new InvalidOperationException($"{fileName} did not start.");
    }

    /// <summary>
    /// Reads the process ID that a stand-in prints once it has started a process.
    /// </summary>
    private static async Task<int> ReadProcessIdAsync(Process standIn, CancellationToken token)
    {
        string? line = await standIn.StandardOutput.ReadLineAsync(token).AsTask().WaitAsync(s_limit, token);
        Assert.IsNotNull(line, "The stand-in exited before it started a process.");
        return int.Parse(line, NumberStyles.None, CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Ends a stand-in and its process, and waits for the stand-in to exit. One that another account runs exits once
    /// its process has been killed as that account.
    /// </summary>
    private static async Task EndAsync(PostgresServerAccount account, Process standIn, int? server)
    {
        if (account.Name is null)
        {
            standIn.Kill(entireProcessTree: true);
        }
        else if (server is { } process)
        {
            await account.SignalAsync("KILL", [process]);
        }

        await standIn.WaitForExitAsync().WaitAsync(s_limit);
    }
}

using Ankus.Testing;

namespace Ankus.IntegrationTests;

/// <summary>
/// Cancels first starts and lets them time out while <c>initdb</c> runs, and checks that nothing of <c>initdb</c>
/// outlives them.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class PostgresTestClusterInitDbTests(TestContext context)
{
    /// <summary>
    /// How long a start that the test has released, canceled or let run out of time may take to finish.
    /// </summary>
    private static readonly TimeSpan s_endLimit = TimeSpan.FromMinutes(2);

    /// <summary>
    /// A first start that is canceled, or whose <c>StartupTimeout</c> passes, while <c>initdb</c>'s single-user
    /// <c>postgres</c> is held after creating its shared memory waits for <c>initdb</c>, and fails once the test
    /// releases it. The <c>postgres</c> process exits on its own and removes its segment, and the data directory is
    /// removed. Ending <c>initdb</c>'s process tree at once would have killed that process and left the segment, and for
    /// another account ending <c>sudo</c> alone would have left <c>initdb</c> running as its data directory was deleted.
    /// </summary>
    /// <param name="timeOut">Whether the start runs out of time, or is canceled.</param>
    /// <param name="otherAccount">Whether another account runs <c>initdb</c>.</param>
    [TestMethod]
    [DataRow(false, false, DisplayName = "canceled, this account")]
    [DataRow(true, false, DisplayName = "timed out, this account")]
    [DataRow(false, true, DisplayName = "canceled, another account")]
    [DataRow(true, true, DisplayName = "timed out, another account")]
    public async Task FirstStartsEndedWhileInitDbRunsLetItFinish(bool timeOut, bool otherAccount)
    {
        CancellationToken token = context.CancellationToken;
        string? account = otherAccount ? IntegrationEnvironment.RequireRunAsAccount() : null;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using HeldInitDb held = await HeldInitDb.CreateAsync(defaults.Installation!, account, token);
        PostgresTestClusterOptions options = held.CreateOptions(defaults);
        using var canceling = CancellationTokenSource.CreateLinkedTokenSource(token);
        Task<PostgresTestCluster> starting = held.Track(PostgresTestCluster.StartAsync(options, canceling.Token));
        await held.Gate.WaitForServerAsync(starting, token);
        using ServerFootprint footprint = await ServerFootprint.FindInitDbServerAsync(held.DataDirectoryBase, token);
        await footprint.AssertHasSegmentAsync(token);
        if (timeOut)
        {
            Assert.AreEqual(1, held.Clock.Expire());
        }
        else
        {
            await canceling.CancelAsync();
        }

        Task finished = await Task.WhenAny(starting, Task.Delay(TimeSpan.FromSeconds(2), token));
        Assert.AreNotSame(starting, finished, "The start returned while initdb was still running.");
        held.Gate.Release();
        if (timeOut)
        {
            InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => starting.WaitAsync(s_endLimit, token));
            Assert.StartsWith($"PostgreSQL startup exceeded StartupTimeout ({options.StartupTimeout}).", error.Message);
            Assert.IsInstanceOfType<OperationCanceledException>(error.InnerException);
        }
        else
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => starting.WaitAsync(s_endLimit, token));
            Assert.IsFalse(token.IsCancellationRequested);
        }

        await footprint.AssertGoneAsync(token);
        await held.AssertEmptyAsync(token);
    }

    /// <summary>
    /// A first start whose <c>StartupTimeout</c> passes while <c>initdb</c>'s single-user <c>postgres</c> is held for good
    /// ends <c>initdb</c> once <c>ShutdownTimeout</c> has passed as well. It kills that process, removes the shared
    /// memory segment the process leaves, and fails with the startup timeout, whose cause reports <c>initdb</c>. No
    /// process, segment or data directory remains.
    /// </summary>
    /// <param name="otherAccount">Whether another account runs <c>initdb</c>.</param>
    [TestMethod]
    [DataRow(false, DisplayName = "this account")]
    [DataRow(true, DisplayName = "another account")]
    public async Task FirstStartsWhoseInitDbNeverFinishesEndIt(bool otherAccount)
    {
        CancellationToken token = context.CancellationToken;
        string? account = otherAccount ? IntegrationEnvironment.RequireRunAsAccount() : null;
        PostgresTestClusterOptions defaults = await IntegrationEnvironment.CreateOptionsAsync(token);
        await using HeldInitDb held = await HeldInitDb.CreateAsync(defaults.Installation!, account, token);
        PostgresTestClusterOptions options = held.CreateOptions(defaults);
        Task<PostgresTestCluster> starting = held.Track(PostgresTestCluster.StartAsync(options, token));
        await held.Gate.WaitForServerAsync(starting, token);
        using ServerFootprint footprint = await ServerFootprint.FindInitDbServerAsync(held.DataDirectoryBase, token);
        await footprint.AssertHasSegmentAsync(token);
        Assert.AreEqual(1, held.Clock.Expire());
        await ExpireWaitAsync(held.Clock, starting, token);
        InvalidOperationException error = await Assert.ThrowsExactlyAsync<InvalidOperationException>(() => starting.WaitAsync(s_endLimit, token));
        Assert.StartsWith($"PostgreSQL startup exceeded StartupTimeout ({options.StartupTimeout}).", error.Message);
        Assert.IsInstanceOfType<InvalidOperationException>(error.InnerException);
        Assert.StartsWith($"initdb did not finish within ShutdownTimeout ({options.ShutdownTimeout})", error.InnerException.Message);
        await footprint.AssertGoneAsync(token);
        await held.AssertEmptyAsync(token);
    }

    /// <summary>
    /// Expires a start's wait for <c>initdb</c> once the start has begun it, or returns when the start finishes first.
    /// </summary>
    private static async Task ExpireWaitAsync(ManualTimeProvider clock, Task starting, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        while (!starting.IsCompleted && clock.Expire() == 0)
        {
            await Task.WhenAny(starting, Task.Delay(20, limit.Token));
            limit.Token.ThrowIfCancellationRequested();
        }
    }
}

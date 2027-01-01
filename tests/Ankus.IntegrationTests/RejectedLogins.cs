using System.Net.Sockets;
using Ankus.Testing;
using Npgsql;

namespace Ankus.IntegrationTests;

/// <summary>
/// Checks logins that a test cluster's server rejects with a FATAL error.
/// </summary>
internal static class RejectedLogins
{
    private const string Fatal = "]: FATAL:  ";

    /// <summary>
    /// Asserts that the server rejects a login with a FATAL error of the given SQLSTATE and logs it, and returns the
    /// error's message text.
    /// </summary>
    /// <remarks>
    /// A backend that rejects a login leaves its socket for process exit to close. Windows closes it with a reset and
    /// drops what the client has received but not read yet, so there the client can see only the reset, and the error
    /// comes from the server log, which records it on every platform. Npgsql retries a failed login once without GSS
    /// encryption, so one login can log the error twice. The cluster must set <c>log_error_verbosity = verbose</c>,
    /// which puts each error's SQLSTATE in the log.
    /// </remarks>
    internal static async Task<string> AssertAsync(PostgresTestCluster cluster, Func<Task> login, string sqlState, CancellationToken token)
    {
        int before = ReadFatalErrors(cluster).Count;
        NpgsqlException failure = await Assert.ThrowsAsync<NpgsqlException>(login);
        List<(string SqlState, string Message)> errors = ReadFatalErrors(cluster);
        for (int attempt = 0; attempt < 100 && errors.Count == before; attempt++)
        {
            await Task.Delay(100, token);
            errors = ReadFatalErrors(cluster);
        }

        (string loggedState, string logged) = Assert.ContainsSingle(errors.Skip(before).Distinct());
        Assert.AreEqual(sqlState, loggedState);
        if (failure is PostgresException error)
        {
            Assert.AreEqual("FATAL", error.InvariantSeverity);
            Assert.AreEqual(sqlState, error.SqlState);
            Assert.AreEqual(logged, error.MessageText);
            return error.MessageText;
        }

        Assert.IsTrue(OperatingSystem.IsWindows(), failure.ToString());
        IOException transport = Assert.IsInstanceOfType<IOException>(failure.InnerException);
        SocketException socket = Assert.IsInstanceOfType<SocketException>(transport.InnerException);
        Assert.AreEqual(SocketError.ConnectionReset, socket.SocketErrorCode);
        return logged;
    }

    /// <summary>
    /// Reads each FATAL error in the server log as its SQLSTATE and message text. The harness's log line prefix ends
    /// with <c>]: </c>, and verbose errors begin with their SQLSTATE.
    /// </summary>
    private static List<(string SqlState, string Message)> ReadFatalErrors(PostgresTestCluster cluster) =>
    [
        .. cluster.ReadServerLog().Split('\n')
            .Select(static line => (Line: line, Start: line.IndexOf(Fatal, StringComparison.Ordinal)))
            .Where(static entry => entry.Start >= 0)
            .Select(static entry => entry.Line[(entry.Start + Fatal.Length)..].TrimEnd('\r'))
            .Select(static error => (error[..5], error[7..])),
    ];
}

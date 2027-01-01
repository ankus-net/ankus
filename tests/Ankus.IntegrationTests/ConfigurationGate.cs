using System.IO.Pipes;
using Ankus.Testing;
using Microsoft.Win32.SafeHandles;

namespace Ankus.IntegrationTests;

/// <summary>
/// A configuration file that a server includes and cannot finish reading until the test releases it, which holds the
/// postmaster before it writes <c>postmaster.pid</c>. On Unix the file is a FIFO, and on Windows a named pipe.
/// </summary>
/// <remarks>
/// The postmaster reads <c>postgresql.conf</c> twice while it starts and <c>postgresql.auto.conf</c> once, so the
/// include belongs in <c>postgresql.auto.conf</c>, where the harness writes
/// <see cref="PostgresTestClusterOptions.PostgreSqlConfiguration"/>.
/// </remarks>
/// <param name="path">The file the server includes.</param>
/// <param name="directory">The directory that holds the FIFO, or null on Windows.</param>
/// <param name="pipe">The named pipe on Windows, or null on Unix.</param>
/// <param name="opened">Our end of the gate, once the server has opened its own.</param>
internal sealed class ConfigurationGate(string path, string? directory, NamedPipeServerStream? pipe, Task<IDisposable> opened)
    : IAsyncDisposable
{
    private bool _released;

    /// <summary>
    /// Gets the configuration line that includes the gate.
    /// </summary>
    internal string Setting => "include '" + path.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Creates a gate that waits for a server to open it.
    /// </summary>
    /// <param name="token">Cancels creating the FIFO.</param>
    /// <returns>The gate, which the caller disposes.</returns>
    internal static async Task<ConfigurationGate> CreateAsync(CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            string name = "ankus-gate-" + Guid.NewGuid().ToString("N");
            var server = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            return new ConfigurationGate(@"\\.\pipe\" + name, null, server, ConnectAsync(server));
        }

        DirectoryInfo directory = Directory.CreateTempSubdirectory("ankus-gate-");
        string fifo = Path.Join(directory.FullName, "gate.conf");
        string[] arguments = [fifo];
        ProcessResult made = await ProcessRunner.RunAsync("mkfifo", arguments, new Dictionary<string, string?>(), token);
        made.EnsureSuccess("mkfifo", arguments);
        // Opening a FIFO to write waits until a reader opens it.
        return new ConfigurationGate(fifo, directory.FullName, null,
            Task.Run<IDisposable>(() => File.OpenHandle(fifo, FileMode.Open, FileAccess.Write), CancellationToken.None));
    }

    /// <summary>
    /// Waits until the server has opened the gate and is blocked reading it.
    /// </summary>
    /// <param name="starting">The start, which fails the wait if it finishes first.</param>
    /// <param name="token">Cancels waiting.</param>
    /// <returns>A task completing once the server reads the gate.</returns>
    internal async Task WaitForServerAsync(Task starting, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        Task finished = await Task.WhenAny(opened, starting).WaitAsync(limit.Token);
        if (finished == starting)
        {
            await starting;
            Assert.Fail("The start finished before the server read its configuration.");
        }
    }

    /// <summary>
    /// Ends the gate's content, so the server reads it as empty and goes on starting.
    /// </summary>
    internal void Release()
    {
        _released = true;
        opened.Result.Dispose();
    }

    /// <summary>
    /// Releases a server that still reads the gate, and removes the FIFO.
    /// </summary>
    /// <returns>A task completing after cleanup.</returns>
    public async ValueTask DisposeAsync()
    {
        if (pipe is not null)
        {
            // Closing the pipe ends a wait for a server that never connected.
            await pipe.DisposeAsync();
            Task connected = opened;
            await connected.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return;
        }

        if (!_released)
        {
            if (!opened.IsCompleted)
            {
                // A reader of our own lets the writer's open return.
                using SafeFileHandle reader = File.OpenHandle(path, FileMode.Open, FileAccess.Read);
                (await opened).Dispose();
            }
            else
            {
                opened.Result.Dispose();
            }
        }

        Directory.Delete(directory!, recursive: true);
    }

    private static async Task<IDisposable> ConnectAsync(NamedPipeServerStream pipe)
    {
        await pipe.WaitForConnectionAsync();
        return pipe;
    }
}

using System.IO.Pipes;
using Ankus.Testing;
using Microsoft.Win32.SafeHandles;

namespace Ankus.IntegrationTests;

/// <summary>
/// A file that a server cannot finish reading until the test releases it, such as a configuration include that holds
/// the postmaster before it writes <c>postmaster.pid</c>. On Unix the file is a FIFO, and on Windows a named pipe.
/// </summary>
/// <remarks>
/// The postmaster reads <c>postgresql.conf</c> twice while it starts and <c>postgresql.auto.conf</c> once, so the
/// include belongs in <c>postgresql.auto.conf</c>, where the harness writes
/// <see cref="PostgresTestClusterOptions.PostgreSqlConfiguration"/>.
/// </remarks>
internal sealed class ConfigurationGate : IAsyncDisposable
{
    private readonly string _path;

    private readonly string? _directory;

    private readonly NamedPipeServerStream? _pipe;

    private readonly Task<IDisposable> _opened;

    private bool _released;

    /// <summary>
    /// Creates the named pipe on Windows, and starts waiting for a server to open the gate.
    /// </summary>
    /// <param name="path">The file the server includes.</param>
    /// <param name="pipeName">The named pipe's name on Windows, or null for a FIFO that exists.</param>
    /// <param name="directory">The directory that holds the FIFO, or null on Windows.</param>
    private ConfigurationGate(string path, string? pipeName, string? directory)
    {
        _path = path;
        _directory = directory;
        if (pipeName is not null)
        {
            _pipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            _opened = ConnectAsync(_pipe);
        }
        else
        {
            // Opening a FIFO to write waits until a reader opens it.
            _opened = Task.Run<IDisposable>(() => File.OpenHandle(path, FileMode.Open, FileAccess.Write), CancellationToken.None);
        }
    }

    /// <summary>
    /// Gets the gate's path, which a process holds on by reading it to its end.
    /// </summary>
    internal string FilePath => _path;

    /// <summary>
    /// Gets the configuration line that includes the gate.
    /// </summary>
    internal string Setting => "include '" + _path.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Gets SQL statements that read the gate into a table they create and drop, which holds a backend, such as the
    /// single-user <c>postgres</c> that <c>initdb</c> runs once it has created its shared memory, until the test
    /// releases it.
    /// </summary>
    /// <remarks>
    /// <c>COPY</c> reads a file from its start. <c>pg_read_file</c> seeks first, which fails on a FIFO or pipe.
    /// </remarks>
    internal string ReadStatement =>
        "CREATE TABLE ankus_gate (line text); COPY ankus_gate FROM '" + _path.Replace("'", "''", StringComparison.Ordinal) + "'; DROP TABLE ankus_gate;";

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
            return new ConfigurationGate(@"\\.\pipe\" + name, name, null);
        }

        // A server run as another account reads the FIFO too, so others may search its directory and read it.
        DirectoryInfo directory = IntegrationEnvironment.CreateSharedTemporaryDirectory("ankus-gate-");
        directory.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;
        string fifo = Path.Join(directory.FullName, "gate.conf");
        string[] arguments = ["-m", "644", fifo];
        ProcessResult made = await ProcessRunner.RunAsync("mkfifo", arguments, new Dictionary<string, string?>(), token);
        made.EnsureSuccess("mkfifo", arguments);
        return new ConfigurationGate(fifo, null, directory.FullName);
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
        Task finished = await Task.WhenAny(_opened, starting).WaitAsync(limit.Token);
        if (finished == _opened)
        {
            // A gate that failed to open reports why.
            _ = await _opened;
        }
        else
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
        _opened.Result.Dispose();
    }

    /// <summary>
    /// Releases a server that still reads the gate, and removes the FIFO.
    /// </summary>
    /// <returns>A task completing after cleanup.</returns>
    public async ValueTask DisposeAsync()
    {
        if (_pipe is not null)
        {
            // Closing the pipe ends a wait for a server that never connected.
            await _pipe.DisposeAsync();
            Task connected = _opened;
            await connected.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return;
        }

        if (!_released)
        {
            if (!_opened.IsCompleted)
            {
                // A reader of our own lets the writer's open return.
                using SafeFileHandle reader = File.OpenHandle(_path, FileMode.Open, FileAccess.Read);
                (await _opened).Dispose();
            }
            else
            {
                _opened.Result.Dispose();
            }
        }

        Directory.Delete(_directory!, recursive: true);
    }

    private static async Task<IDisposable> ConnectAsync(NamedPipeServerStream pipe)
    {
        await pipe.WaitForConnectionAsync();
        return pipe;
    }
}

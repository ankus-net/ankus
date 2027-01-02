using System.Runtime.InteropServices;
using System.Text;

namespace Ankus.Runtime.Tests;

/// <summary>
/// Checks how <see cref="PgFileSystem"/> encodes its requests, scales block counts, grows its text buffer and turns
/// each native status into a .NET exception, against a scripted native ABI.
/// </summary>
[TestClass]
public sealed unsafe class PgFileSystemTests
{
    private const string WalPath = "/données/🐘 wal";

    /// <summary>
    /// A space request sends the path as UTF-8 with a terminating zero, and each block count is scaled by the block
    /// size the bridge reports.
    /// </summary>
    [TestMethod]
    public void SpaceRequestsSendThePathAndScaleBlocks()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        byte[]? sent = null;
        ulong unit = 4096;
        fixture.Handler = request =>
        {
            Assert.AreEqual(NativeMemoryOperation.FileSystem, request._operation);
            Assert.AreEqual(1, request._flags);
            sent = new ReadOnlySpan<byte>((void*)request._pointer, Encoding.UTF8.GetByteCount(WalPath) + 1).ToArray();
            *(NativeFileSystemSpace*)request._data = new NativeFileSystemSpace { _unit = unit, _blocks = 10, _free = 5, _available = 3 };
            return default;
        };

        Assert.AreEqual(new PgFileSystemSpace(40960, 20480, 12288), PgFileSystem.GetSpace(WalPath));
        Assert.AreSequenceEqual([.. Encoding.UTF8.GetBytes(WalPath), (byte)0], sent!);
        unit = 1;
        Assert.AreEqual(new PgFileSystemSpace(10, 5, 3), PgFileSystem.GetSpace(WalPath));
        Assert.HasCount(2, fixture.Requests);
    }

    /// <summary>
    /// A size that does not fit a <see cref="long"/> is refused, whether the product overflows 64 bits or only the
    /// signed range.
    /// </summary>
    /// <param name="unit">The block size.</param>
    /// <param name="blocks">The total block count.</param>
    [TestMethod]
    [DataRow(2UL, 1UL << 62)]
    [DataRow(4096UL, ulong.MaxValue)]
    [DataRow(1UL, (ulong)long.MaxValue + 1)]
    public void SizesBeyondInt64AreRefused(ulong unit, ulong blocks)
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        fixture.Handler = request =>
        {
            *(NativeFileSystemSpace*)request._data = new NativeFileSystemSpace { _unit = unit, _blocks = blocks };
            return default;
        };

        IOException error = Assert.ThrowsExactly<IOException>(() => PgFileSystem.GetSpace(WalPath));
        Assert.AreEqual($"The file system that holds '{WalPath}' reports more than 9223372036854775807 bytes.", error.Message);
    }

    /// <summary>
    /// The largest size a <see cref="long"/> holds is returned exactly.
    /// </summary>
    [TestMethod]
    public void TheLargestSizeIsExact()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        fixture.Handler = request =>
        {
            *(NativeFileSystemSpace*)request._data = new NativeFileSystemSpace { _unit = 1, _blocks = long.MaxValue, _free = 7, _available = 0 };
            return default;
        };

        Assert.AreEqual(new PgFileSystemSpace(long.MaxValue, 7, 0), PgFileSystem.GetSpace(WalPath));
    }

    /// <summary>
    /// Invalid paths are refused before any request reaches the backend.
    /// </summary>
    [TestMethod]
    public void ArgumentsAreValidatedFirst()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        Assert.ThrowsExactly<ArgumentNullException>(() => PgFileSystem.GetSpace(null!));
        Assert.ThrowsExactly<ArgumentException>(() => PgFileSystem.GetSpace(""));
        Assert.ThrowsExactly<ArgumentException>(() => PgFileSystem.GetSpace("a\0b"));
        Assert.ThrowsExactly<EncoderFallbackException>(() => PgFileSystem.GetSpace("\ud800"));
        Assert.IsEmpty(fixture.Requests);
    }

    /// <summary>
    /// Each failure status becomes the exception .NET raises for the same error, with a message that names the path
    /// and the system's error, and the error code in <see cref="Exception.HResult"/>.
    /// </summary>
    /// <param name="status">The native status.</param>
    /// <param name="type">The expected exception type's name.</param>
    [TestMethod]
    [DataRow(1, nameof(IOException))]
    [DataRow(2, nameof(DirectoryNotFoundException))]
    [DataRow(3, nameof(UnauthorizedAccessException))]
    [DataRow(4, nameof(PathTooLongException))]
    public void FailuresBecomeDotNetExceptions(int status, string type)
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();

        // Both ENOENT and ERROR_FILE_NOT_FOUND are 2.
        fixture.Handler = _ => new NativeMemoryResult { _context = status, _value = 2 };
        Exception error = Assert.Throws<Exception>(() => PgFileSystem.GetSpace(WalPath));
        Assert.AreEqual(type, error.GetType().Name);
        Assert.AreEqual($"Could not read the free space of the file system that holds '{WalPath}': {Marshal.GetPInvokeErrorMessage(2)}",
            error.Message);
        Assert.AreEqual(OperatingSystem.IsWindows() ? unchecked((int)0x80070002) : 2, error.HResult);
    }

    /// <summary>
    /// A missing data directory and a status outside the protocol are reported as broken state, not as file errors.
    /// </summary>
    /// <param name="status">The native status.</param>
    /// <param name="message">The expected message.</param>
    [TestMethod]
    [DataRow(5, "This PostgreSQL process has no data directory.")]
    [DataRow(6, "Invalid file system request.")]
    [DataRow(7, "Invalid file system request.")]
    [DataRow(-1, "Invalid file system request.")]
    public void OtherStatusesAreBridgeErrors(int status, string message)
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        fixture.Handler = _ => new NativeMemoryResult { _context = status };
        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(PgFileSystem.GetWalDirectory);
        Assert.AreEqual(message, error.Message);
    }

    /// <summary>
    /// The WAL directory is <c>pg_wal</c> under the data directory, resolved by the bridge, and a resolved path longer
    /// than the first buffer is read again into one that fits.
    /// </summary>
    [TestMethod]
    public void TheWalDirectoryIsResolvedPgWal()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        string resolved = "/mnt/" + new string('é', 200) + "/wal";
        List<string?> paths = [];
        List<nuint> capacities = [];
        fixture.Handler = request =>
        {
            Assert.AreEqual(NativeMemoryOperation.FileSystem, request._operation);
            paths.Add(request._pointer == 0 ? null : Marshal.PtrToStringUTF8(request._pointer));
            capacities.Add(request._length);
            return Write(request, request._flags == 3 ? "/data dir é" : resolved);
        };

        Assert.AreEqual(resolved, PgFileSystem.GetWalDirectory());
        Assert.AreSequenceEqual([3, 2, 2], fixture.Requests.Select(static request => request._flags));
        Assert.AreSequenceEqual([null, "/data dir é/pg_wal", "/data dir é/pg_wal"], paths);
        Assert.AreSequenceEqual([(nuint)256, (nuint)256, (nuint)Encoding.UTF8.GetByteCount(resolved)], capacities);
    }

    /// <summary>
    /// A failure to resolve <c>pg_wal</c> names the path that was resolved.
    /// </summary>
    [TestMethod]
    public void WalDirectoryFailuresNameThePath()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        fixture.Handler = request => request._flags == 3 ? Write(request, "/data") : new NativeMemoryResult { _context = 2, _value = 2 };
        DirectoryNotFoundException error = Assert.ThrowsExactly<DirectoryNotFoundException>(PgFileSystem.GetWalDirectory);
        Assert.AreEqual("Could not resolve '/data/pg_wal': " + Marshal.GetPInvokeErrorMessage(2), error.Message);
    }

    /// <summary>
    /// A path that is not valid UTF-8 cannot become a .NET string without loss, so it is refused.
    /// </summary>
    [TestMethod]
    public void InvalidUtf8IsRefused()
    {
        using var fixture = new MemoryContextTestFixture();
        using MemoryContextTestFixture.Scope scope = MemoryContextTestFixture.Enter();
        fixture.Handler = request =>
        {
            *(byte*)request._data = 0xFF;
            return new NativeMemoryResult { _length = 1 };
        };

        IOException error = Assert.ThrowsExactly<IOException>(PgFileSystem.GetWalDirectory);
        Assert.AreEqual("Could not read the data directory: the path is not valid UTF-8.", error.Message);
        Assert.IsInstanceOfType<DecoderFallbackException>(error.InnerException);
    }

    /// <summary>
    /// Copies as much of the text as the request's buffer holds and returns its full length, as the bridge does.
    /// </summary>
    private static NativeMemoryResult Write(NativeMemoryRequest request, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        int count = Math.Min(bytes.Length, checked((int)request._length));
        bytes.AsSpan(0, count).CopyTo(new Span<byte>((void*)request._data, count));
        return new NativeMemoryResult { _length = (nuint)bytes.Length };
    }
}

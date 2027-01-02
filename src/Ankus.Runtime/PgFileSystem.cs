using System;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Ankus.CompilerServices;

namespace Ankus;

/// <summary>
/// Reads the size and free space of the file system that holds a path, and finds the directory that holds the
/// server's write-ahead log.
/// </summary>
/// <remarks>
/// <para>
/// A full <c>pg_wal</c> stops PostgreSQL, so an extension that holds back WAL, such as one that keeps replication slots
/// for a subscriber that may be offline for days, watches the disk that holds it. <c>pg_wal</c> is often a symbolic
/// link to another disk, as <c>initdb -X</c> makes it, and on Windows it can be a junction or lie under a folder where
/// another volume is mounted.
/// </para>
/// <para>
/// These methods follow symbolic links, junctions and mount points to the file or directory itself. Linux reads
/// <c>statvfs</c> and macOS <c>statfs</c>, since macOS's <c>statvfs</c> truncates block counts to 32 bits. Windows
/// opens the path, finds the volume that holds it with <c>GetFinalPathNameByHandleW</c> and reads that volume with
/// <c>GetDiskFreeSpaceExW</c>. .NET's <see cref="DriveInfo"/> keeps only a Windows path's drive letter, so it reports
/// the wrong disk for a junction or a folder mount.
/// </para>
/// <para>
/// They work in backends and background workers, with or without a transaction, on the thread PostgreSQL called. A
/// failure raises a .NET exception that names the path and the system's error, which the caller can catch to carry on,
/// and PostgreSQL raises no error of its own. The call waits for the file system as any file access does: a network file system that
/// stops answering can hold it, and a query cancellation takes effect only after it returns.
/// </para>
/// </remarks>
public static class PgFileSystem
{
    private static readonly UTF8Encoding s_utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Reads the size and free space of the file system that holds a path.
    /// </summary>
    /// <param name="path">A file or directory. A relative path starts at the data directory, which is the server's
    /// working directory.</param>
    /// <returns>The file system's total size, free space and the free space the server's user may use.</returns>
    /// <remarks>
    /// On Windows the total size and available space also reflect a disk quota for the server's user, and a network
    /// share reports the space its server gives for the shared directory.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="path"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="path"/> is empty, contains a zero character or is not valid
    /// UTF-16.</exception>
    /// <exception cref="DirectoryNotFoundException">The path, or a directory on the way to it, does not exist.</exception>
    /// <exception cref="UnauthorizedAccessException">The server's user may not reach the path.</exception>
    /// <exception cref="PathTooLongException">The path is longer than the system allows.</exception>
    /// <exception cref="IOException">The system reported another error, whose errno on Unix or HRESULT on Windows is
    /// the exception's <see cref="Exception.HResult"/>.</exception>
    public static unsafe PgFileSystemSpace GetSpace(string path)
    {
        byte[] encoded = Encode(path, nameof(path));
        NativeFileSystemSpace space = default;
        NativeMemoryResult result = Invoke(1, encoded, &space, 0);
        string action = $"Could not read the free space of the file system that holds '{path}'";
        ThrowIfFailed(result, action);
        return new PgFileSystemSpace(ToBytes(space._blocks, space._unit, path), ToBytes(space._free, space._unit, path),
            ToBytes(space._available, space._unit, path));
    }

    /// <summary>
    /// Gets the directory that holds the server's write-ahead log: <c>pg_wal</c> in the data directory, followed
    /// through symbolic links, junctions and mount points to the directory itself.
    /// </summary>
    /// <returns>The directory's absolute path, such as <c>/mnt/wal</c> for a cluster that <c>initdb -X /mnt/wal</c>
    /// created.</returns>
    /// <remarks>
    /// PostgreSQL 13 through 19 open WAL as <c>pg_wal</c> under the data directory and let the operating system follow
    /// whatever link it is. <c>initdb -X</c> makes it a symbolic link, or a junction on Windows, to the directory it is
    /// given. On Windows the path starts with the volume's drive letter, with the folder where a volume that has no
    /// drive letter is mounted, or with a network path's share. A volume reached only by its GUID keeps the
    /// <c>\\?\Volume{...}\</c> form.
    /// </remarks>
    /// <exception cref="DirectoryNotFoundException"><c>pg_wal</c>, or the directory it links to, does not exist.</exception>
    /// <exception cref="UnauthorizedAccessException">The server's user may not reach the directory.</exception>
    /// <exception cref="IOException">The system reported another error, or the path is not valid UTF-8.</exception>
    public static string GetWalDirectory()
    {
        // initdb names the directory this way on every platform, and Windows accepts the forward slash.
        string wal = ReadText(3, null, "Could not read the data directory") + "/pg_wal";
        return ReadText(2, Encode(wal, nameof(wal)), $"Could not resolve '{wal}'");
    }

    private static byte[] Encode(string path, string parameterName)
    {
        ArgumentException.ThrowIfNullOrEmpty(path, parameterName);
        if (path.Contains('\0', StringComparison.Ordinal))
        {
            throw new ArgumentException("A path cannot contain a zero character.", parameterName);
        }

        byte[] bytes = new byte[s_utf8.GetByteCount(path) + 1];
        s_utf8.GetBytes(path, bytes);
        return bytes;
    }

    private static long ToBytes(ulong blocks, ulong unit, string path)
    {
        ulong high = Math.BigMul(blocks, unit, out ulong low);
        if (high != 0 || low > long.MaxValue)
        {
            throw new IOException(string.Create(CultureInfo.InvariantCulture,
                $"The file system that holds '{path}' reports more than {long.MaxValue} bytes."));
        }

        return (long)low;
    }

    /// <summary>
    /// Reads text that the bridge writes into a buffer, growing the buffer when the text is longer.
    /// </summary>
    private static unsafe string ReadText(int operation, byte[]? path, string action)
    {
        byte[] buffer = new byte[256];
        while (true)
        {
            NativeMemoryResult result;
            fixed (byte* address = buffer)
            {
                result = Invoke(operation, path, address, buffer.Length);
            }

            ThrowIfFailed(result, action);
            int length = checked((int)result._length);
            if (length <= buffer.Length)
            {
                try
                {
                    return s_utf8.GetString(buffer, 0, length);
                }
                catch (DecoderFallbackException exception)
                {
                    throw new IOException(action + ": the path is not valid UTF-8.", exception);
                }
            }

            buffer = new byte[length];
        }
    }

    private static unsafe NativeMemoryResult Invoke(int operation, byte[]? path, void* data, int length)
    {
        NativeMemoryResult result;
        fixed (byte* address = path)
        {
            NativeMemoryRequest request = new()
            {
                _operation = NativeMemoryOperation.FileSystem,
                _flags = operation,
                _pointer = (nint)address,
                _data = (nint)data,
                _length = (nuint)length,
            };
            NativeMemoryContext.Invoke(ref request, out result);
        }

        return result;
    }

    /// <summary>
    /// Raises the .NET exception that .NET raises for the same system error.
    /// </summary>
    private static void ThrowIfFailed(in NativeMemoryResult result, string action)
    {
        int status = unchecked((int)result._context);
        if (status == 0)
        {
            return;
        }

        if (status is < 1 or > 4)
        {
            throw new InvalidOperationException(status == 5 ? "This PostgreSQL process has no data directory." : "Invalid file system request.");
        }

        int error = unchecked((int)result._value);
        string message = action + ": " + Marshal.GetPInvokeErrorMessage(error);
        int code = OperatingSystem.IsWindows() && error > 0 ? unchecked((int)(0x80070000u | ((uint)error & 0xFFFFu))) : error;
        throw status switch
        {
            2 => new DirectoryNotFoundException(message) { HResult = code },
            3 => new UnauthorizedAccessException(message) { HResult = code },
            4 => new PathTooLongException(message) { HResult = code },
            _ => new IOException(message, code),
        };
    }
}

using System.Runtime.InteropServices;

namespace Ankus.CompilerServices;

/// <summary>
/// Receives a file system's block size and block counts from the native file system operation.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct NativeFileSystemSpace
{
    /// <summary>
    /// Carries the size of one counted block in bytes, which is one on Windows, where counts are bytes.
    /// </summary>
    internal ulong _unit;
    /// <summary>
    /// Carries the file system's total block count.
    /// </summary>
    internal ulong _blocks;
    /// <summary>
    /// Carries the free block count, including blocks reserved for the superuser.
    /// </summary>
    internal ulong _free;
    /// <summary>
    /// Carries the block count available to the calling process's user.
    /// </summary>
    internal ulong _available;
}

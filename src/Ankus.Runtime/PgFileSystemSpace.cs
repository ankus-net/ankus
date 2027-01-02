namespace Ankus;

/// <summary>
/// Describes the size and free space of one file system, in bytes, as <see cref="PgFileSystem.GetSpace"/> read them.
/// </summary>
/// <param name="TotalSize">The file system's total size.</param>
/// <param name="TotalFreeSpace">The free space, including any that only a superuser may use.</param>
/// <param name="AvailableFreeSpace">The free space that the server's operating system user may use.</param>
/// <remarks>
/// The names follow <see cref="System.IO.DriveInfo"/>. Each value is a snapshot: other processes change free space at
/// any time, and some file systems, such as ZFS datasets that share a pool, change their total size too.
/// </remarks>
public readonly record struct PgFileSystemSpace(long TotalSize, long TotalFreeSpace, long AvailableFreeSpace);

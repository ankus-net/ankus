using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace Ankus.Testing;

/// <summary>
/// Writes files, such as private keys, that only the current account can read.
/// </summary>
internal static class PrivateFile
{
    /// <summary>
    /// Writes UTF-8 text to a new file readable only by the current account: mode 0600 on Unix, which PostgreSQL and
    /// libpq require of a private key, and on Windows an access list that grants the current user alone.
    /// </summary>
    /// <param name="path">The absolute path of a file that does not exist yet.</param>
    /// <param name="contents">The text to write.</param>
    /// <exception cref="IOException">The file already exists.</exception>
    internal static void Write(string path, string contents)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(contents);
        using FileStream stream = Create(path);
        stream.Write(bytes);
    }

    private static FileStream Create(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            SecurityIdentifier user = identity.User
                ?? throw new InvalidOperationException("The current Windows account has no security identifier.");
            var security = new FileSecurity();
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.SetOwner(user);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
            return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadPermissions,
                FileShare.None, 4096, FileOptions.None, security);
        }

        return new FileStream(path, new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.Write,
            Share = FileShare.None,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        });
    }
}

using System.Formats.Tar;
using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace Ankus.Tool;

/// <summary>
/// Writes a Debian binary package: an <c>ar</c> archive of <c>debian-binary</c>, a gzipped control tarball and a gzipped
/// data tarball, as <c>dpkg-deb --build</c> lays it out.
/// </summary>
internal static class DebPackageWriter
{
    private static readonly DateTimeOffset s_epoch = DateTimeOffset.FromUnixTimeSeconds(0);

    /// <summary>
    /// Writes a package.
    /// </summary>
    /// <param name="package">The package's metadata and files.</param>
    /// <param name="path">The <c>.deb</c> file to write.</param>
    internal static void Write(DistributionPackage package, string path)
    {
        byte[] data = Tarball(writer =>
        {
            foreach (string directory in package.Directories)
            {
                writer.WriteEntry(Entry(TarEntryType.Directory, "./" + directory.Trim('/') + "/", UnixFileMode.UserRead | UnixFileMode.UserWrite |
                    UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute, null));
            }

            foreach (DistributionPackageFile file in package.Files)
            {
                writer.WriteEntry(Entry(TarEntryType.RegularFile, "." + file.Destination, (UnixFileMode)file.Mode, File.ReadAllBytes(file.Source)));
            }
        });
        long installedKilobytes = (package.Files.Sum(static file => new FileInfo(file.Source).Length) + 1023) / 1024;
        var control = new StringBuilder();
        control.Append("Package: ").Append(package.Name).Append('\n');
        control.Append("Version: ").Append(package.Version).Append('\n');
        control.Append("Architecture: ").Append(package.Architecture).Append('\n');
        control.Append("Maintainer: ").Append(package.Maintainer).Append('\n');
        control.Append("Installed-Size: ").Append(installedKilobytes.ToString(CultureInfo.InvariantCulture)).Append('\n');
        AppendRelations(control, "Depends", package.Depends);
        AppendRelations(control, "Conflicts", package.Conflicts);
        AppendRelations(control, "Provides", package.Provides);
        AppendRelations(control, "Replaces", package.Replaces);
        control.Append("Section: database\nPriority: optional\n");
        string[] description = package.Description.Split('\n');
        control.Append("Description: ").Append(description[0]).Append('\n');
        foreach (string line in description.Skip(1))
        {
            control.Append(' ').Append(line.Length == 0 ? "." : line).Append('\n');
        }

        byte[] controlTarball = Tarball(writer =>
        {
            writer.WriteEntry(Entry(TarEntryType.Directory, "./", (UnixFileMode)Convert.ToInt32("755", 8), null));
            writer.WriteEntry(Entry(TarEntryType.RegularFile, "./control", (UnixFileMode)Convert.ToInt32("644", 8), Encoding.UTF8.GetBytes(control.ToString())));
            foreach ((string name, string script) in package.Scripts.OrderBy(static script => script.Key, StringComparer.Ordinal))
            {
                writer.WriteEntry(Entry(TarEntryType.RegularFile, "./" + name, (UnixFileMode)Convert.ToInt32("755", 8), Encoding.UTF8.GetBytes(script)));
            }
        });
        using FileStream output = File.Create(path);
        output.Write("!<arch>\n"u8);
        Member(output, "debian-binary", "2.0\n"u8);
        Member(output, "control.tar.gz", controlTarball);
        Member(output, "data.tar.gz", data);
    }

    private static void AppendRelations(StringBuilder control, string field, IReadOnlyList<string> values)
    {
        if (values.Count != 0)
        {
            control.Append(field).Append(": ").Append(string.Join(", ", values)).Append('\n');
        }
    }

    private static GnuTarEntry Entry(TarEntryType type, string name, UnixFileMode mode, byte[]? content)
    {
        var entry = new GnuTarEntry(type, name)
        {
            Mode = mode,
            ModificationTime = s_epoch,
            Uid = 0,
            Gid = 0,
            UserName = "root",
            GroupName = "root",
        };
        if (content is not null)
        {
            entry.DataStream = new MemoryStream(content);
        }

        return entry;
    }

    private static byte[] Tarball(Action<TarWriter> write)
    {
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        using (var writer = new TarWriter(gzip, TarEntryFormat.Gnu, leaveOpen: true))
        {
            write(writer);
        }

        return compressed.ToArray();
    }

    // An ar member: a 60-byte header of space-padded fields, then the content padded to an even length.
    private static void Member(Stream output, string name, ReadOnlySpan<byte> content)
    {
        string header = name.PadRight(16) + "0".PadRight(12) + "0".PadRight(6) + "0".PadRight(6) + "100644".PadRight(8) +
            content.Length.ToString(CultureInfo.InvariantCulture).PadRight(10) + "`\n";
        output.Write(Encoding.ASCII.GetBytes(header));
        output.Write(content);
        if (content.Length % 2 != 0)
        {
            output.WriteByte((byte)'\n');
        }
    }
}

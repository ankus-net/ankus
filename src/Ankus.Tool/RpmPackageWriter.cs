using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Ankus.Tool;

/// <summary>
/// Writes an RPM v4 binary package: a lead, a signature header with the size and digests, the main header, and a gzipped
/// <c>cpio</c> payload, as <c>rpmbuild</c> lays it out.
/// </summary>
internal static class RpmPackageWriter
{
    private const int TypeInt16 = 3;
    private const int TypeInt32 = 4;
    private const int TypeString = 6;
    private const int TypeBinary = 7;
    private const int TypeStringArray = 8;
    private const int TypeI18NString = 9;

    // RPMSENSE_LESS, RPMSENSE_GREATER and RPMSENSE_EQUAL, and RPMSENSE_RPMLIB for rpmlib() requirements.
    private const int Less = 0x02;
    private const int Greater = 0x04;
    private const int Equal = 0x08;
    private const int RpmLib = 0x1000000;

    /// <summary>
    /// Writes a package.
    /// </summary>
    /// <param name="package">The package's metadata and files.</param>
    /// <param name="path">The <c>.rpm</c> file to write.</param>
    internal static void Write(DistributionPackage package, string path)
    {
        const string Release = "1";
        DistributionPackageFile[] files = [.. package.Files.OrderBy(static file => file.Destination, StringComparer.Ordinal)];
        byte[][] contents = [.. files.Select(static file => File.ReadAllBytes(file.Source))];
        byte[] cpio = Cpio(files, contents);
        byte[] payload;
        using (var compressed = new MemoryStream())
        {
            using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
            {
                gzip.Write(cpio);
            }

            payload = compressed.ToArray();
        }

        var header = new RpmHeader();
        header.Strings(100, TypeStringArray, ["C"]);
        header.String(1000, package.Name);
        header.String(1001, package.Version);
        header.String(1002, Release);
        header.Strings(1004, TypeI18NString, [package.Description.Split('\n')[0]]);
        header.Strings(1005, TypeI18NString, [package.Description]);
        header.Int32s(1006, [0]);
        header.String(1007, "localhost");
        header.Int32s(1009, [checked((int)contents.Sum(static content => (long)content.Length))]);
        header.String(1014, package.License);
        header.String(1015, package.Maintainer);
        header.Strings(1016, TypeI18NString, ["Unspecified"]);
        header.String(1021, "linux");
        header.String(1022, package.Architecture);
        (string Debian, int Body, int Program)[] scripts = [("preinst", 1023, 1085), ("postinst", 1024, 1086), ("prerm", 1025, 1087), ("postrm", 1026, 1088)];
        foreach ((string debian, int body, int program) in scripts)
        {
            if (package.Scripts.TryGetValue(debian, out string? script))
            {
                header.String(body, script);
                header.String(program, "/bin/sh");
            }
        }

        if (files.Length != 0)
        {
            string[] directories = [.. files.Select(static file => file.Destination[..(file.Destination.LastIndexOf('/') + 1)]).Distinct(StringComparer.Ordinal)];
            header.Int32s(1028, [.. contents.Select(static content => content.Length)]);
            header.Int16s(1030, [.. files.Select(static file => (short)(0x8000 | (file.Mode & 0xFFF)))]);
            header.Int16s(1033, [.. files.Select(static _ => (short)0)]);
            header.Int32s(1034, [.. files.Select(static _ => 0)]);
            header.Strings(1035, TypeStringArray, [.. contents.Select(static content => Convert.ToHexStringLower(SHA256.HashData(content)))]);
            header.Strings(1036, TypeStringArray, [.. files.Select(static _ => string.Empty)]);
            header.Int32s(1037, [.. files.Select(static _ => 0)]);
            header.Strings(1039, TypeStringArray, [.. files.Select(static _ => "root")]);
            header.Strings(1040, TypeStringArray, [.. files.Select(static _ => "root")]);
            header.Int32s(1045, [.. files.Select(static _ => -1)]);
            header.Int32s(1095, [.. files.Select(static _ => 1)]);
            header.Int32s(1096, [.. Enumerable.Range(1, files.Length)]);
            header.Strings(1097, TypeStringArray, [.. files.Select(static _ => string.Empty)]);
            header.Int32s(1116, [.. files.Select(file => Array.IndexOf(directories, file.Destination[..(file.Destination.LastIndexOf('/') + 1)]))]);
            header.Strings(1117, TypeStringArray, [.. files.Select(static file => file.Destination[(file.Destination.LastIndexOf('/') + 1)..])]);
            header.Strings(1118, TypeStringArray, directories);
            header.Int32s(5011, [8]);
        }

        // A binary package names its source package; rpm reads a package without one as a source package.
        header.String(1044, $"{package.Name}-{package.Version}-{Release}.src.rpm");
        (string Name, int Flags, string Version)[] provides =
            [(package.Name, Equal, package.Version + "-" + Release), .. package.Provides.Select(Relation)];
        (string Name, int Flags, string Version)[] requires =
        [
            .. package.Depends.Select(Relation),
            ("rpmlib(CompressedFileNames)", Less | Equal | RpmLib, "3.0.4-1"),
            ("rpmlib(FileDigests)", Less | Equal | RpmLib, "4.6.0-1"),
            ("rpmlib(PayloadFilesHavePrefix)", Less | Equal | RpmLib, "4.0-1"),
        ];
        header.Relations(1047, 1112, 1113, provides);
        header.Relations(1049, 1048, 1050, requires);
        header.Relations(1054, 1053, 1055, [.. package.Conflicts.Select(Relation)]);
        header.Relations(1090, 1114, 1115, [.. package.Replaces.Select(Relation)]);
        header.String(1064, "4.18.0");
        header.String(1124, "cpio");
        header.String(1125, "gzip");
        header.String(1126, "9");
        header.Strings(5092, TypeStringArray, [Convert.ToHexStringLower(SHA256.HashData(payload))]);
        header.Int32s(5093, [8]);
        byte[] main = header.Build(63);

        var signature = new RpmHeader();
        // rpm 4.14 and later verify the header's SHA-256 digest and the payload's, so the package needs no MD5 or SHA-1.
        signature.Strings(273, TypeString, [Convert.ToHexStringLower(SHA256.HashData(main))]);
        signature.Int32s(1000, [checked(main.Length + payload.Length)]);
        signature.Int32s(1007, [cpio.Length]);
        byte[] signed = signature.Build(62);

        using FileStream output = File.Create(path);
        output.Write(Lead(package, Release));
        output.Write(signed);
        output.Write(new byte[(8 - (signed.Length % 8)) % 8]);
        output.Write(main);
        output.Write(payload);
    }

    // A dependency written as "name", or "name op version" with op one of <, <=, =, >=, >.
    private static (string Name, int Flags, string Version) Relation(string text)
    {
        string[] parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 1)
        {
            return (parts[0], 0, string.Empty);
        }

        int flags = parts.Length == 3 ? parts[1] switch
        {
            "<" => Less,
            "<=" => Less | Equal,
            "=" or "==" => Equal,
            ">=" => Greater | Equal,
            ">" => Greater,
            _ => throw new ArgumentException($"'{text}' has no relation operator rpm knows."),
        } : throw new ArgumentException($"'{text}' is not a package name or a name, an operator and a version.");
        return (parts[0], flags, parts[2]);
    }

    private static byte[] Lead(DistributionPackage package, string release)
    {
        byte[] lead = new byte[96];
        lead[0] = 0xED;
        lead[1] = 0xAB;
        lead[2] = 0xEE;
        lead[3] = 0xDB;
        lead[4] = 3;
        BinaryPrimitives.WriteInt16BigEndian(lead.AsSpan(6), 0);
        BinaryPrimitives.WriteInt16BigEndian(lead.AsSpan(8), (short)(package.Architecture == "aarch64" ? 19 : 1));
        byte[] name = Encoding.UTF8.GetBytes($"{package.Name}-{package.Version}-{release}");
        name.AsSpan(0, Math.Min(name.Length, 65)).CopyTo(lead.AsSpan(10));
        BinaryPrimitives.WriteInt16BigEndian(lead.AsSpan(76), 1);
        BinaryPrimitives.WriteInt16BigEndian(lead.AsSpan(78), 5);
        return lead;
    }

    // A newc cpio archive of the files, named with a leading "." as rpm's payload names them.
    private static byte[] Cpio(DistributionPackageFile[] files, byte[][] contents)
    {
        using var output = new MemoryStream();
        for (int index = 0; index < files.Length; index++)
        {
            CpioEntry(output, "." + files[index].Destination, index + 1, 0x8000 | (files[index].Mode & 0xFFF), contents[index]);
        }

        CpioEntry(output, "TRAILER!!!", 0, 0, []);
        return output.ToArray();
    }

    private static void CpioEntry(Stream output, string name, int inode, int mode, byte[] content)
    {
        byte[] nameBytes = Encoding.UTF8.GetBytes(name);
        string header = "070701" + string.Concat(new[] { inode, mode, 0, 0, 1, 0, content.Length, 0, 0, 0, 0, nameBytes.Length + 1, 0 }
            .Select(static value => value.ToString("x8", CultureInfo.InvariantCulture)));
        output.Write(Encoding.ASCII.GetBytes(header));
        output.Write(nameBytes);
        output.WriteByte(0);
        Pad(output);
        output.Write(content);
        Pad(output);
    }

    private static void Pad(Stream output)
    {
        while (output.Position % 4 != 0)
        {
            output.WriteByte(0);
        }
    }

    /// <summary>
    /// Builds an RPM header: its index of tagged entries, sorted by tag after the region entry, and the aligned data they
    /// point into, closed by the region trailer.
    /// </summary>
    private sealed class RpmHeader
    {
        private readonly SortedDictionary<int, (int Type, int Count, byte[] Data)> _entries = [];

        internal void String(int tag, string value) => _entries[tag] = (TypeString, 1, [.. Encoding.UTF8.GetBytes(value), 0]);

        internal void Strings(int tag, int type, string[] values)
            => _entries[tag] = (type, values.Length, [.. values.SelectMany(static value => Encoding.UTF8.GetBytes(value).Append((byte)0))]);

        internal void Int32s(int tag, IReadOnlyList<int> values)
        {
            byte[] data = new byte[values.Count * 4];
            for (int index = 0; index < values.Count; index++)
            {
                BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(index * 4), values[index]);
            }

            _entries[tag] = (TypeInt32, values.Count, data);
        }

        internal void Int16s(int tag, IReadOnlyList<short> values)
        {
            byte[] data = new byte[values.Count * 2];
            for (int index = 0; index < values.Count; index++)
            {
                BinaryPrimitives.WriteInt16BigEndian(data.AsSpan(index * 2), values[index]);
            }

            _entries[tag] = (TypeInt16, values.Count, data);
        }

        internal void Relations(int names, int flags, int versions, (string Name, int Flags, string Version)[] relations)
        {
            if (relations.Length == 0)
            {
                return;
            }

            Strings(names, TypeStringArray, [.. relations.Select(static relation => relation.Name)]);
            Int32s(flags, [.. relations.Select(static relation => relation.Flags)]);
            Strings(versions, TypeStringArray, [.. relations.Select(static relation => relation.Version)]);
        }

        internal byte[] Build(int region)
        {
            using var data = new MemoryStream();
            var index = new List<(int Tag, int Type, int Offset, int Count)>();
            foreach ((int tag, (int type, int count, byte[] bytes)) in _entries)
            {
                int alignment = type switch
                {
                    TypeInt16 => 2,
                    TypeInt32 => 4,
                    _ => 1,
                };
                while (data.Position % alignment != 0)
                {
                    data.WriteByte(0);
                }

                index.Add((tag, type, (int)data.Position, count));
                data.Write(bytes);
            }

            // The region entry comes first and points at a trailer that ends the data, whose offset counts back over the index.
            int entries = index.Count + 1;
            int trailerOffset = (int)data.Position;
            byte[] trailer = new byte[16];
            BinaryPrimitives.WriteInt32BigEndian(trailer, region);
            BinaryPrimitives.WriteInt32BigEndian(trailer.AsSpan(4), TypeBinary);
            BinaryPrimitives.WriteInt32BigEndian(trailer.AsSpan(8), -(entries * 16));
            BinaryPrimitives.WriteInt32BigEndian(trailer.AsSpan(12), 16);
            data.Write(trailer);
            index.Insert(0, (region, TypeBinary, trailerOffset, 16));

            using var output = new MemoryStream();
            output.Write([0x8E, 0xAD, 0xE8, 0x01, 0, 0, 0, 0]);
            Span<byte> number = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(number, entries);
            output.Write(number);
            BinaryPrimitives.WriteInt32BigEndian(number, (int)data.Length);
            output.Write(number);
            foreach ((int tag, int type, int offset, int count) in index)
            {
                foreach (int value in new[] { tag, type, offset, count })
                {
                    BinaryPrimitives.WriteInt32BigEndian(number, value);
                    output.Write(number);
                }
            }

            output.Write(data.ToArray());
            return output.ToArray();
        }
    }
}

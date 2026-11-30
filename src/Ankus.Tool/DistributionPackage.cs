namespace Ankus.Tool;

/// <summary>
/// Describes an RPM or DEB package of an extension, as pgrx's <c>[package.metadata.rpm]</c> and
/// <c>[package.metadata.deb]</c> do.
/// </summary>
/// <param name="Name">The package name.</param>
/// <param name="Version">The package version.</param>
/// <param name="Architecture">The package architecture, such as <c>x86_64</c> or <c>amd64</c>.</param>
/// <param name="Description">The description; its first line is the summary.</param>
/// <param name="License">The license.</param>
/// <param name="Maintainer">The maintainer.</param>
/// <param name="Depends">The packages it requires.</param>
/// <param name="Conflicts">The packages it conflicts with.</param>
/// <param name="Provides">The capabilities it provides.</param>
/// <param name="Replaces">The packages it replaces.</param>
/// <param name="Files">The files it installs.</param>
/// <param name="Scripts">Maintainer scripts by Debian name: <c>preinst</c>, <c>postinst</c>, <c>prerm</c> and <c>postrm</c>.</param>
internal sealed record DistributionPackage(string Name, string Version, string Architecture, string Description, string License, string Maintainer,
    IReadOnlyList<string> Depends, IReadOnlyList<string> Conflicts, IReadOnlyList<string> Provides, IReadOnlyList<string> Replaces,
    IReadOnlyList<DistributionPackageFile> Files, IReadOnlyDictionary<string, string> Scripts)
{
    /// <summary>
    /// Gets the directories that hold the files, parents first, without a leading slash.
    /// </summary>
    internal IReadOnlyList<string> Directories
    {
        get
        {
            var directories = new SortedSet<string>(StringComparer.Ordinal);
            foreach (DistributionPackageFile file in Files)
            {
                string? directory = Path.GetDirectoryName(file.Destination)?.Replace('\\', '/');
                while (directory is { Length: > 1 })
                {
                    _ = directories.Add(directory.TrimStart('/'));
                    directory = Path.GetDirectoryName(directory)?.Replace('\\', '/');
                }
            }

            return [.. directories];
        }
    }
}

/// <summary>
/// Names a file a package installs.
/// </summary>
/// <param name="Source">The file to read.</param>
/// <param name="Destination">The absolute path it installs to.</param>
/// <param name="Mode">Its permission bits.</param>
internal sealed record DistributionPackageFile(string Source, string Destination, int Mode);

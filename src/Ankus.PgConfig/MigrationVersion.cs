using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using NuGet.Versioning;

namespace Ankus.PgConfig;

/// <summary>
/// Orders extension versions as pgrx's <c>migrate</c> does: as semantic versions, padding <c>1</c> and <c>1.2</c> to three
/// parts, while keeping the label as it is spelled on disk.
/// </summary>
internal sealed class MigrationVersion : IComparable<MigrationVersion>, IEquatable<MigrationVersion>
{
    private readonly SemanticVersion _version;

    private MigrationVersion(string label, SemanticVersion version)
    {
        Label = label;
        _version = version;
    }

    /// <summary>
    /// Gets the version as it is spelled.
    /// </summary>
    internal string Label { get; }

    /// <summary>
    /// Gets whether the version has a prerelease suffix, which no released upgrade script targets.
    /// </summary>
    internal bool IsPrerelease => _version.IsPrerelease;

    /// <summary>
    /// Parses a version, with an optional leading <c>v</c>.
    /// </summary>
    /// <param name="label">The version's text.</param>
    /// <returns>The version, or null when it isn't one that can be ordered.</returns>
    internal static MigrationVersion? Parse(string label)
    {
        label = label.Trim();
        string bare = label.StartsWith('v') ? label[1..] : label;
        int split = bare.IndexOfAny(['-', '+']);
        string core = split < 0 ? bare : bare[..split];
        string suffix = split < 0 ? string.Empty : bare[split..];
        string padding = core.Split('.').Length switch
        {
            1 => ".0.0",
            2 => ".0",
            _ => string.Empty,
        };
        return SemanticVersion.TryParse(core + padding + suffix, out SemanticVersion? version) ? new MigrationVersion(label, version) : null;
    }

    /// <summary>
    /// Gets the next patch version, without a prerelease suffix.
    /// </summary>
    /// <returns>The next patch version.</returns>
    internal MigrationVersion NextPatch()
    {
        var next = new SemanticVersion(_version.Major, _version.Minor, checked(_version.Patch + 1));
        return new MigrationVersion(next.ToNormalizedString(), next);
    }

    /// <summary>
    /// Orders by semantic version, then by spelling.
    /// </summary>
    /// <param name="other">The other version.</param>
    /// <returns>The comparison.</returns>
    public int CompareTo(MigrationVersion? other)
    {
        if (other is null)
        {
            return 1;
        }

        int order = _version.CompareTo(other._version, VersionComparison.VersionReleaseMetadata);
        return order != 0 ? order : string.CompareOrdinal(Label, other.Label);
    }

    /// <inheritdoc />
    public bool Equals(MigrationVersion? other) => other is not null && CompareTo(other) == 0;

    /// <inheritdoc />
    public override bool Equals(object? obj) => obj is MigrationVersion other && Equals(other);

    /// <inheritdoc />
    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Label);

    /// <inheritdoc />
    public override string ToString() => Label;

    /// <summary>
    /// Compares two versions.
    /// </summary>
    /// <param name="left">The left version.</param>
    /// <param name="right">The right version.</param>
    /// <returns>Whether the left is newer.</returns>
    public static bool operator >(MigrationVersion left, MigrationVersion right) => left.CompareTo(right) > 0;

    /// <summary>
    /// Compares two versions.
    /// </summary>
    /// <param name="left">The left version.</param>
    /// <param name="right">The right version.</param>
    /// <returns>Whether the left is older.</returns>
    public static bool operator <(MigrationVersion left, MigrationVersion right) => left.CompareTo(right) < 0;

    /// <summary>
    /// Compares two versions.
    /// </summary>
    /// <param name="left">The left version.</param>
    /// <param name="right">The right version.</param>
    /// <returns>Whether the left is not older.</returns>
    public static bool operator >=(MigrationVersion left, MigrationVersion right) => left.CompareTo(right) >= 0;

    /// <summary>
    /// Compares two versions.
    /// </summary>
    /// <param name="left">The left version.</param>
    /// <param name="right">The right version.</param>
    /// <returns>Whether the left is not newer.</returns>
    public static bool operator <=(MigrationVersion left, MigrationVersion right) => left.CompareTo(right) <= 0;

    /// <summary>
    /// Compares two versions.
    /// </summary>
    /// <param name="left">The left version.</param>
    /// <param name="right">The right version.</param>
    /// <returns>Whether they are equal.</returns>
    public static bool operator ==(MigrationVersion? left, MigrationVersion? right) => left is null ? right is null : left.Equals(right);

    /// <summary>
    /// Compares two versions.
    /// </summary>
    /// <param name="left">The left version.</param>
    /// <param name="right">The right version.</param>
    /// <returns>Whether they differ.</returns>
    public static bool operator !=(MigrationVersion? left, MigrationVersion? right) => !(left == right);
}

/// <summary>
/// Names an upgrade script in <c>sql/</c> and the version it upgrades to.
/// </summary>
/// <param name="Target">The version the script upgrades to.</param>
/// <param name="Path">The script's path.</param>
internal sealed record MigrationScript(MigrationVersion Target, string Path)
{
    /// <summary>
    /// Reads the version an upgrade script named <c>extname--from--to.sql</c> upgrades to.
    /// </summary>
    /// <param name="fileName">The script's file name.</param>
    /// <param name="extension">The extension's name.</param>
    /// <returns>The target version, or null for another file.</returns>
    internal static MigrationVersion? TargetOf(string fileName, string extension)
    {
        string prefix = extension + "--";
        if (!fileName.StartsWith(prefix, StringComparison.Ordinal) || !fileName.EndsWith(".sql", StringComparison.Ordinal))
        {
            return null;
        }

        string versions = fileName[prefix.Length..^".sql".Length];
        int separator = versions.LastIndexOf("--", StringComparison.Ordinal);
        return separator < 0 ? null : MigrationVersion.Parse(versions[(separator + 2)..]);
    }

    /// <summary>
    /// Lists the upgrade scripts in a directory, oldest target first.
    /// </summary>
    /// <param name="directory">The <c>sql/</c> directory.</param>
    /// <param name="extension">The extension's name.</param>
    /// <returns>The scripts.</returns>
    internal static List<MigrationScript> List(string directory, string extension)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        List<MigrationScript> scripts = [];
        foreach ((string path, MigrationVersion target) in Directory.EnumerateFiles(directory)
            .Select(path => (path, TargetOf(System.IO.Path.GetFileName(path), extension)))
            .Where(static pair => pair.Item2 is not null).Select(static pair => (pair.path, pair.Item2!)))
        {
            scripts.Add(new MigrationScript(target, path));
        }

        scripts.Sort(static (left, right) => left.Target.CompareTo(right.Target));
        return scripts;
    }

    /// <summary>
    /// Chooses the version fragments assemble into: the extension's version when it is newer than every script's target,
    /// or the patch after the newest target.
    /// </summary>
    /// <param name="scripts">The upgrade scripts, oldest target first.</param>
    /// <param name="explicitVersion">A version given on the command line, or null.</param>
    /// <param name="current">The extension's version.</param>
    /// <returns>The target version.</returns>
    internal static MigrationVersion ResolveTarget(IReadOnlyList<MigrationScript> scripts, string? explicitVersion, MigrationVersion current)
    {
        if (explicitVersion is not null)
        {
            string text = explicitVersion.Trim();
            return MigrationVersion.Parse(text.StartsWith('v') ? text[1..] : text) ??
                throw new ArgumentException($"'{explicitVersion}' is not a version Ankus can order.", nameof(explicitVersion));
        }

        return scripts.Count == 0 ? current : current > scripts[^1].Target ? current : scripts[^1].Target.NextPatch();
    }

    /// <summary>
    /// Formats a version for an error message.
    /// </summary>
    internal static string Describe(MigrationVersion version) => string.Format(CultureInfo.InvariantCulture, "'{0}'", version);
}

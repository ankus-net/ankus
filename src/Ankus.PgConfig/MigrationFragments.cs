using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Ankus.PgConfig;

/// <summary>
/// Reads, orders and assembles SQL migration fragments, as pgrx's <c>migrate</c> does: one small file of upgrade SQL per
/// change, kept in an unreleased directory until a release assembles them into an upgrade script.
/// </summary>
internal static partial class MigrationFragments
{
    /// <summary>
    /// Begins the line that records an assembled fragment in an upgrade script.
    /// </summary>
    internal const string MarkerPrefix = "-- Fragment: ";

    /// <summary>
    /// Loads every fragment in a directory: the <c>.sql</c> files whose names don't start with a period.
    /// </summary>
    /// <param name="directory">The unreleased directory.</param>
    /// <returns>The fragments, unordered.</returns>
    internal static List<MigrationFragment> Load(string directory)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        List<MigrationFragment> fragments = [];
        foreach (string path in Directory.EnumerateFiles(directory).Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(path);
            if (name.StartsWith('.') || !name.EndsWith(".sql", StringComparison.Ordinal))
            {
                continue;
            }

            string content = File.ReadAllText(path);
            fragments.Add(new MigrationFragment(path, name, MigrationFragmentId.Parse(name), ParseDependencies(content), content));
        }

        return fragments;
    }

    /// <summary>
    /// Reads the <c>-- depends-on:</c> and <c>/* depends-on: */</c> lists of a fragment, each entry an ID, an ID with a
    /// leading <c>#</c>, or a file name.
    /// </summary>
    /// <param name="content">The fragment's SQL.</param>
    /// <returns>The dependencies, without repeats, in the order written.</returns>
    internal static List<MigrationDependency> ParseDependencies(string content)
    {
        List<MigrationDependency> dependencies = [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match match in DependsOn().Matches(content))
        {
            foreach (string item in match.Groups[1].Value.Split(',').Select(static raw => raw.Trim()))
            {
                if (item.Length == 0)
                {
                    continue;
                }

                MigrationDependency dependency;
                if (item.EndsWith(".sql", StringComparison.Ordinal))
                {
                    dependency = new MigrationDependency(null, item);
                }
                else
                {
                    string token = item.TrimStart('#').Trim();
                    if (token.Length == 0)
                    {
                        continue;
                    }

                    dependency = new MigrationDependency(MigrationFragmentId.FromToken(token), null);
                }

                if (seen.Add(dependency.ToString()))
                {
                    dependencies.Add(dependency);
                }
            }
        }

        return dependencies;
    }

    /// <summary>
    /// Lists the dependencies that name neither a fragment nor a fragment an assembled script records.
    /// </summary>
    /// <param name="fragments">The fragments.</param>
    /// <param name="shipped">The fragments assembled scripts record.</param>
    /// <returns>Each unresolved dependency with the fragment that declares it.</returns>
    internal static List<(MigrationFragment Fragment, MigrationDependency Dependency)> Unresolved(IReadOnlyList<MigrationFragment> fragments,
        MigrationShippedFragments shipped)
    {
        var ids = fragments.Select(static fragment => fragment.Id).ToHashSet();
        var names = fragments.Select(static fragment => fragment.FileName).ToHashSet(StringComparer.Ordinal);
        List<(MigrationFragment, MigrationDependency)> unresolved = [];
        foreach (MigrationFragment fragment in fragments)
        {
            foreach (MigrationDependency dependency in fragment.Dependencies)
            {
                bool local = dependency.Id is MigrationFragmentId id ? ids.Contains(id) : names.Contains(dependency.FileName!);
                if (!local && !shipped.Satisfies(dependency))
                {
                    unresolved.Add((fragment, dependency));
                }
            }
        }

        return unresolved;
    }

    /// <summary>
    /// Finds each fragment's direct prerequisites: every fragment its dependencies name.
    /// </summary>
    /// <param name="fragments">The fragments.</param>
    /// <returns>For each fragment, the indexes of its prerequisites.</returns>
    internal static List<SortedSet<int>> Prerequisites(IReadOnlyList<MigrationFragment> fragments)
    {
        var byId = new Dictionary<MigrationFragmentId, List<int>>();
        var byName = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int index = 0; index < fragments.Count; index++)
        {
            if (!byId.TryGetValue(fragments[index].Id, out List<int>? list))
            {
                byId[fragments[index].Id] = list = [];
            }

            list.Add(index);
            byName[fragments[index].FileName] = index;
        }

        List<SortedSet<int>> result = [];
        for (int index = 0; index < fragments.Count; index++)
        {
            var prerequisites = new SortedSet<int>();
            foreach (MigrationDependency dependency in fragments[index].Dependencies)
            {
                IEnumerable<int> targets = dependency.Id is MigrationFragmentId id
                    ? byId.GetValueOrDefault(id) ?? []
                    : byName.TryGetValue(dependency.FileName!, out int named) ? [named] : [];
                foreach (int target in targets.Where(target => target != index))
                {
                    _ = prerequisites.Add(target);
                }
            }

            result.Add(prerequisites);
        }

        return result;
    }

    /// <summary>
    /// Orders fragments so each runs after its prerequisites, and otherwise by ID, numbers first, then by file name.
    /// </summary>
    /// <param name="fragments">The fragments.</param>
    /// <returns>The ordered fragments.</returns>
    /// <exception cref="InvalidOperationException">The dependencies form a cycle.</exception>
    internal static List<MigrationFragment> Sort(IReadOnlyList<MigrationFragment> fragments)
    {
        List<SortedSet<int>> prerequisites = Prerequisites(fragments);
        int[] degrees = [.. prerequisites.Select(static set => set.Count)];
        List<int>[] dependents = Dependents(prerequisites);
        var ready = new SortedSet<int>(Enumerable.Range(0, fragments.Count).Where(index => degrees[index] == 0), Comparer<int>.Create((left, right) =>
        {
            int order = fragments[left].Id.CompareTo(fragments[right].Id);
            order = order != 0 ? order : string.CompareOrdinal(fragments[left].FileName, fragments[right].FileName);
            return order != 0 ? order : left.CompareTo(right);
        }));
        List<MigrationFragment> sorted = [];
        while (ready.Count != 0)
        {
            int current = ready.Min;
            _ = ready.Remove(current);
            sorted.Add(fragments[current]);
            foreach (int dependent in dependents[current])
            {
                degrees[dependent]--;
                if (degrees[dependent] == 0)
                {
                    _ = ready.Add(dependent);
                }
            }
        }

        if (sorted.Count != fragments.Count)
        {
            string names = string.Join(", ", Enumerable.Range(0, fragments.Count).Where(index => degrees[index] > 0).Select(index => fragments[index].FileName));
            throw new InvalidOperationException("circular or unresolved dependency among migration fragments: " + names);
        }

        return sorted;
    }

    // The fragments that name each fragment as a prerequisite.
    private static List<int>[] Dependents(List<SortedSet<int>> prerequisites)
    {
        List<int>[] dependents = [.. prerequisites.Select(static _ => new List<int>())];
        for (int index = 0; index < prerequisites.Count; index++)
        {
            foreach (int prerequisite in prerequisites[index])
            {
                dependents[prerequisite].Add(index);
            }
        }

        return dependents;
    }

    /// <summary>
    /// Writes ordered fragments as one upgrade script, each under a banner whose marker records its file name.
    /// </summary>
    /// <param name="extension">The extension's name.</param>
    /// <param name="target">The version the script upgrades to.</param>
    /// <param name="fragments">The ordered fragments.</param>
    /// <returns>The script's SQL.</returns>
    internal static string Assemble(string extension, string target, IReadOnlyList<MigrationFragment> fragments)
    {
        const string Separator = "-- ============================================================================";
        var content = new StringBuilder();
        content.Append(CultureInfo.InvariantCulture, $"\\echo Use \"ALTER EXTENSION {extension} UPDATE TO '{target}'\" to load this file. \\quit\n");
        foreach (MigrationFragment fragment in fragments)
        {
            content.Append('\n').Append(Separator).Append('\n').Append(MarkerPrefix).Append(fragment.FileName).Append('\n').Append(Separator).Append('\n');
            content.Append(fragment.Content.Trim()).Append('\n');
        }

        return content.ToString();
    }

    [GeneratedRegex(@"(?i)(?:--|/\*)\s*depends-on:\s*([^\n*]+?)(?:\*/|\n|$)")]
    private static partial Regex DependsOn();
}

/// <summary>
/// Identifies a fragment: the leading number of a name such as <c>101.add_shout.sql</c>, or the part before the first period.
/// Numbers order before slugs.
/// </summary>
/// <param name="Number">The number, or null for a slug.</param>
/// <param name="Slug">The slug, or null for a number.</param>
internal readonly partial record struct MigrationFragmentId(ulong? Number, string? Slug) : IComparable<MigrationFragmentId>
{
    /// <summary>
    /// Reads a fragment's ID from its file name.
    /// </summary>
    /// <param name="fileName">The file name.</param>
    /// <returns>The ID.</returns>
    internal static MigrationFragmentId Parse(string fileName)
    {
        Match number = NumberPrefix().Match(fileName);
        if (number.Success && ulong.TryParse(number.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value))
        {
            return new MigrationFragmentId(value, null);
        }

        int period = fileName.IndexOf('.', StringComparison.Ordinal);
        return new MigrationFragmentId(null, period < 0 ? fileName : fileName[..period]);
    }

    /// <summary>
    /// Reads an ID written in a dependency list.
    /// </summary>
    /// <param name="token">The ID.</param>
    /// <returns>The ID.</returns>
    internal static MigrationFragmentId FromToken(string token)
        => ulong.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out ulong value) ? new MigrationFragmentId(value, null) : new MigrationFragmentId(null, token);

    /// <inheritdoc />
    public int CompareTo(MigrationFragmentId other)
        => (Number, other.Number) switch
        {
            (ulong left, ulong right) => left.CompareTo(right),
            (ulong, null) => -1,
            (null, ulong) => 1,
            _ => string.CompareOrdinal(Slug, other.Slug),
        };

    /// <inheritdoc />
    public override string ToString() => Number?.ToString(CultureInfo.InvariantCulture) ?? Slug!;

    [GeneratedRegex(@"\A(\d+)\.")]
    private static partial Regex NumberPrefix();
}

/// <summary>
/// Names a fragment a fragment depends on, by ID or by file name.
/// </summary>
/// <param name="Id">The ID, or null for a file name.</param>
/// <param name="FileName">The file name, or null for an ID.</param>
internal sealed record MigrationDependency(MigrationFragmentId? Id, string? FileName)
{
    /// <inheritdoc />
    public override string ToString() => Id?.ToString() ?? FileName!;
}

/// <summary>
/// Holds one fragment.
/// </summary>
/// <param name="Path">The file's path.</param>
/// <param name="FileName">The file name.</param>
/// <param name="Id">The fragment's ID.</param>
/// <param name="Dependencies">The fragments it depends on.</param>
/// <param name="Content">The fragment's SQL.</param>
internal sealed record MigrationFragment(string Path, string FileName, MigrationFragmentId Id, IReadOnlyList<MigrationDependency> Dependencies,
    string Content);

/// <summary>
/// Records the fragments that assembled upgrade scripts name in their <c>-- Fragment:</c> markers, which satisfy
/// dependencies as an unreleased fragment does.
/// </summary>
internal sealed class MigrationShippedFragments
{
    private readonly Dictionary<string, string> _names = new(StringComparer.Ordinal);
    private readonly HashSet<MigrationFragmentId> _ids = [];

    /// <summary>
    /// Reads the markers of the released upgrade scripts.
    /// </summary>
    /// <param name="scripts">The upgrade scripts.</param>
    /// <returns>The shipped fragments.</returns>
    internal static MigrationShippedFragments FromScripts(IEnumerable<MigrationScript> scripts)
    {
        var shipped = new MigrationShippedFragments();
        foreach (MigrationScript script in scripts)
        {
            foreach (string name in File.ReadLines(script.Path)
                .Where(static line => line.StartsWith(MigrationFragments.MarkerPrefix, StringComparison.Ordinal))
                .Select(static line => line[MigrationFragments.MarkerPrefix.Length..].Trim()).Where(static name => name.Length > 0))
            {
                _ = shipped._ids.Add(MigrationFragmentId.Parse(name));
                _ = shipped._names.TryAdd(name, script.Path);
            }
        }

        return shipped;
    }

    /// <summary>
    /// Finds the script that shipped a fragment.
    /// </summary>
    /// <param name="fileName">The fragment's file name.</param>
    /// <returns>The script's path, or null.</returns>
    internal string? ShippedIn(string fileName) => _names.GetValueOrDefault(fileName);

    /// <summary>
    /// Tests whether a dependency names a shipped fragment.
    /// </summary>
    /// <param name="dependency">The dependency.</param>
    /// <returns>Whether a released script records it.</returns>
    internal bool Satisfies(MigrationDependency dependency)
        => dependency.Id is MigrationFragmentId id ? _ids.Contains(id) : _names.ContainsKey(dependency.FileName!);
}

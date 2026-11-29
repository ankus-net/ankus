using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Ankus.PgConfig;

/// <summary>
/// Checks migration fragments as pgrx's <c>migrate check</c> does: that their dependencies resolve and form no cycle,
/// that a fragment touching an object another fragment creates declares it, and optionally that fragments keep released
/// and unreleased changes apart, match an upstream branch, and leave released scripts alone.
/// </summary>
public static class ExtensionMigrationChecks
{
    /// <summary>
    /// Runs the checks.
    /// </summary>
    /// <param name="project">The extension's fragment settings.</param>
    /// <param name="baseReference">A Git revision: only fragments changed since it are checked, and released scripts it has must
    /// be unchanged.</param>
    /// <param name="upstream">A Git revision every fragment must exist on, byte for byte.</param>
    /// <param name="denyMixedObjects">Whether to reject a fragment that mixes released and unreleased objects, or unreleased objects of
    /// several prerequisites.</param>
    /// <param name="token">Cancels Git.</param>
    /// <returns>The issues found.</returns>
    public static async Task<IReadOnlyList<ExtensionMigrationIssue>> RunAsync(ExtensionMigrationProject project, string? baseReference, string? upstream,
        bool denyMixedObjects, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(project);
        return await RunAsync(project.Settings, baseReference, upstream, denyMixedObjects, token).ConfigureAwait(false);
    }

    private static async Task<List<ExtensionMigrationIssue>> RunAsync(MigrationProject project, string? baseReference, string? upstream,
        bool denyMixedObjects, CancellationToken token)
    {
        List<ExtensionMigrationIssue> issues = [];
        HashSet<string>? changed = null;
        if (baseReference is not null)
        {
            await VerifyReferenceAsync(project.ProjectDirectory, baseReference + "^{commit}", token);
            issues.AddRange(await ModifiedReleasedScriptsAsync(project, baseReference, token));
            changed = await ChangedFragmentsAsync(project.UnreleasedDirectory, baseReference, token);
        }

        if (upstream is not null)
        {
            await VerifyReferenceAsync(project.ProjectDirectory, upstream + "^{tree}", token);
        }

        List<MigrationScript> scripts = MigrationScript.List(project.SqlDirectory, project.ExtensionName);
        MigrationShippedFragments shipped = MigrationShippedFragments.FromScripts(scripts.Where(static script => !script.Target.IsPrerelease));
        List<MigrationFragment> fragments = MigrationFragments.Load(project.UnreleasedDirectory);
        if (upstream is not null)
        {
            issues.AddRange(await UpstreamDivergencesAsync(project.UnreleasedDirectory, fragments, upstream, token));
        }

        issues.AddRange(Lint(project.UnreleasedDirectory, fragments, shipped, changed, denyMixedObjects));
        return issues;
    }

    /// <summary>
    /// Checks fragments' dependencies and the objects they touch.
    /// </summary>
    /// <param name="directory">The unreleased directory.</param>
    /// <param name="fragments">The fragments.</param>
    /// <param name="shipped">The fragments released scripts record.</param>
    /// <param name="changed">The changed fragments' file names, or null to check all of them.</param>
    /// <param name="denyMixedObjects">Whether to reject mixed fragments.</param>
    /// <returns>The issues.</returns>
    internal static List<ExtensionMigrationIssue> Lint(string directory, IReadOnlyList<MigrationFragment> fragments, MigrationShippedFragments shipped,
        IReadOnlySet<string>? changed, bool denyMixedObjects)
    {
        List<ExtensionMigrationIssue> issues = [];
        foreach ((MigrationFragment fragment, MigrationDependency dependency) in MigrationFragments.Unresolved(fragments, shipped))
        {
            issues.Add(new ExtensionMigrationIssue(fragment.Path, fragment.FileName, ExtensionMigrationRule.UnresolvedDependency,
                $"Fragment declares '-- depends-on: {dependency}', which was not found in unreleased fragments or assembled scripts in `sql/`"));
        }

        List<MigrationFragment> sorted;
        try
        {
            sorted = MigrationFragments.Sort(fragments);
        }
        catch (InvalidOperationException error)
        {
            issues.Add(new ExtensionMigrationIssue(directory, "unreleased", ExtensionMigrationRule.DagCycle, error.Message));
            return issues;
        }

        issues.AddRange(LintSorted(sorted, changed, denyMixedObjects));
        return issues;
    }

    /// <summary>
    /// Formats issues as text, JSON or GitHub annotations.
    /// </summary>
    /// <param name="issues">The issues.</param>
    /// <param name="format">The format.</param>
    /// <returns>The report.</returns>
    public static string Render(IReadOnlyList<ExtensionMigrationIssue> issues, string format)
    {
        var output = new StringBuilder();
        switch (format)
        {
            case "json":
                output.Append('[');
                for (int index = 0; index < issues.Count; index++)
                {
                    ExtensionMigrationIssue issue = issues[index];
                    output.Append(index == 0 ? string.Empty : ",").Append("{\"file\":").Append(Json(issue.File)).Append(",\"filename\":")
                        .Append(Json(issue.FileName)).Append(",\"rule\":").Append(Json(issue.Rule.Name)).Append(",\"message\":")
                        .Append(Json(issue.Message)).Append('}');
                }

                output.Append("]\n");
                break;
            case "github":
                foreach (ExtensionMigrationIssue issue in issues)
                {
                    output.Append("::error file=").Append(issue.File).Append(",title=").Append(issue.Rule.Name).Append("::")
                        .Append(issue.Message.Replace("%", "%25", StringComparison.Ordinal).Replace("\n", "%0A", StringComparison.Ordinal)).Append('\n');
                }

                break;
            default:
                foreach (ExtensionMigrationIssue issue in issues)
                {
                    output.Append(issue.FileName).Append(": [").Append(issue.Rule.Name).Append("] ").Append(issue.Message).Append('\n');
                }

                break;
        }

        return output.ToString();
    }

    private static string Json(string value)
    {
        var builder = new StringBuilder("\"");
        foreach (char character in value)
        {
            builder.Append(character switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                '\n' => "\\n",
                '\r' => "\\r",
                '\t' => "\\t",
                _ when character < 0x20 => "\\u" + ((int)character).ToString("x4", System.Globalization.CultureInfo.InvariantCulture),
                _ => character.ToString(),
            });
        }

        return builder.Append('"').ToString();
    }

    // For each fragment of a sorted list, every fragment guaranteed to run before it, declared or inherited.
    private static List<HashSet<int>> TransitivePrerequisites(IReadOnlyList<MigrationFragment> sorted)
    {
        List<HashSet<int>> transitive = [];
        foreach (SortedSet<int> direct in MigrationFragments.Prerequisites(sorted))
        {
            var all = new HashSet<int>(direct);
            foreach (int prerequisite in direct)
            {
                all.UnionWith(transitive[prerequisite]);
            }

            transitive.Add(all);
        }

        return transitive;
    }

    private static List<ExtensionMigrationIssue> LintSorted(List<MigrationFragment> fragments, IReadOnlySet<string>? changed, bool denyMixedObjects)
    {
        List<List<MigrationObject>> touched = [.. fragments.Select(static fragment => MigrationSql.TouchedObjects(fragment.Content))];

        // Every fragment that creates or replaces each object, wherever it falls in the order.
        var creators = new Dictionary<(string Kind, string Name), List<(MigrationObject Object, int Owner)>>();
        for (int index = 0; index < touched.Count; index++)
        {
            foreach (MigrationObject item in touched[index].Where(static item => item.Verb is MigrationVerb.Create or MigrationVerb.Replace))
            {
                if (!creators.TryGetValue((item.Kind, item.Name), out List<(MigrationObject, int)>? list))
                {
                    creators[(item.Kind, item.Name)] = list = [];
                }

                list.Add((item, index));
            }
        }

        bool IsChanged(int index) => changed is null || changed.Contains(fragments[index].FileName);
        List<HashSet<int>> guaranteedBefore = TransitivePrerequisites(fragments);
        List<ExtensionMigrationIssue> issues = [];
        for (int index = 0; index < fragments.Count; index++)
        {
            MigrationFragment fragment = fragments[index];
            var orderingOwners = new SortedSet<int>();
            var unreleasedOwners = new SortedSet<MigrationFragmentId>();
            List<string> releasedObjects = [];
            foreach (MigrationObject item in touched[index])
            {
                List<(MigrationObject Object, int Owner)> same = [.. (creators.GetValueOrDefault((item.Kind, item.Name)) ?? [])
                    .Where(creator => creator.Object.SameObject(item))];

                // Only a plain CREATE proves an object is new. CREATE OR REPLACE may change something that already shipped,
                // and a DROP before a later CREATE drops the released object before recreating it.
                bool createdInUnreleased = same.Any(creator => creator.Object.Verb == MigrationVerb.Create &&
                    (creator.Owner <= index || item.Verb == MigrationVerb.Alter));
                if (item.Verb != MigrationVerb.Create && !createdInUnreleased)
                {
                    releasedObjects.Add(item.ToString());
                }

                foreach ((MigrationObject creator, int owner) in same)
                {
                    if (owner == index || fragments[owner].Id == fragment.Id)
                    {
                        continue;
                    }

                    // An earlier creator has to stay earlier. A later one is a problem for an ALTER, which needs the object
                    // to exist; two creations are reported from the later side.
                    if (owner < index || item.Verb == MigrationVerb.Alter)
                    {
                        _ = orderingOwners.Add(owner);
                        if (creator.Verb == MigrationVerb.Create)
                        {
                            _ = unreleasedOwners.Add(fragments[owner].Id);
                        }
                    }
                }
            }

            foreach (int owner in orderingOwners)
            {
                if (guaranteedBefore[index].Contains(owner) || !(IsChanged(index) || IsChanged(owner)))
                {
                    continue;
                }

                MigrationFragmentId id = fragments[owner].Id;
                issues.Add(new ExtensionMigrationIssue(fragment.Path, fragment.FileName, ExtensionMigrationRule.UndeclaredDependency,
                    $"Fragment touches unreleased object(s) from fragment `{id}` but does not declare '-- depends-on: {id}'"));
            }

            if (denyMixedObjects && IsChanged(index) && unreleasedOwners.Count != 0)
            {
                string owners = string.Join(", ", unreleasedOwners);
                if (releasedObjects.Count != 0)
                {
                    issues.Add(new ExtensionMigrationIssue(fragment.Path, fragment.FileName, ExtensionMigrationRule.MixedObjects,
                        $"Fragment mixes modifications to already-released objects ({string.Join(", ", releasedObjects)}) with unreleased objects from fragment(s) [{owners}]"));
                }
                else if (unreleasedOwners.Count > 1)
                {
                    issues.Add(new ExtensionMigrationIssue(fragment.Path, fragment.FileName, ExtensionMigrationRule.MixedObjects,
                        $"Fragment touches unreleased objects from multiple prerequisite fragments [{owners}]; split into one fragment per prerequisite so each can be backported independently"));
                }
            }
        }

        return issues;
    }

    private static async Task VerifyReferenceAsync(string directory, string specification, CancellationToken token)
    {
        if (await GitAsync(directory, ["rev-parse", "--verify", "--quiet", specification], token) is not { Code: 0 })
        {
            throw new InvalidOperationException($"git ref `{specification}` could not be resolved");
        }
    }

    // The fragments added or modified since they diverged from the base revision.
    private static async Task<HashSet<string>> ChangedFragmentsAsync(string directory, string baseReference, CancellationToken token)
    {
        if (!Directory.Exists(directory))
        {
            return [];
        }

        (int code, string output) = await GitAsync(directory,
            ["diff", "--relative", "--name-only", "--no-renames", "--diff-filter=AM", "-z", baseReference + "...HEAD"], token);
        return code != 0
            ? throw new InvalidOperationException("git diff failed: " + output)
            : [.. output.Split('\0').Where(static path => path.EndsWith(".sql", StringComparison.Ordinal) && !path.Contains('/', StringComparison.Ordinal))];
    }

    // The released upgrade scripts modified or deleted since the base revision.
    private static async Task<List<ExtensionMigrationIssue>> ModifiedReleasedScriptsAsync(MigrationProject project, string baseReference, CancellationToken token)
    {
        (int code, string output) = await GitAsync(project.ProjectDirectory,
            ["diff", "--relative", "--name-status", "--no-renames", "--diff-filter=MD", "-z", baseReference + "...HEAD", "--", "sql"], token);
        if (code != 0)
        {
            throw new InvalidOperationException("git diff failed: " + output);
        }

        string[] parts = [.. output.Split('\0').Where(static part => part.Length != 0)];
        List<ExtensionMigrationIssue> issues = [];
        for (int index = 0; index + 1 < parts.Length; index += 2)
        {
            string path = parts[index + 1].Replace('\\', '/');
            if (!path.StartsWith("sql/", StringComparison.Ordinal) || path[4..].Contains('/', StringComparison.Ordinal) ||
                MigrationScript.TargetOf(path[4..], project.ExtensionName) is not MigrationVersion target)
            {
                continue;
            }

            string action = parts[index] == "D" ? "deleted" : "modified";
            issues.Add(new ExtensionMigrationIssue(Path.Join(project.ProjectDirectory, path), path[4..], ExtensionMigrationRule.ReleasedScriptModified,
                $"Upgrade script `{path[4..]}` (targeting `{target}`) was {action}; shipped upgrade scripts in `sql/` are immutable. Add new schema changes as a migration fragment instead."));
        }

        return issues;
    }

    // Every fragment must exist at the same path on the upstream revision with identical bytes.
    private static async Task<List<ExtensionMigrationIssue>> UpstreamDivergencesAsync(string directory, List<MigrationFragment> fragments, string upstream,
        CancellationToken token)
    {
        if (fragments.Count == 0)
        {
            return [];
        }

        (int code, string prefix) = await GitAsync(directory, ["rev-parse", "--show-prefix"], token);
        if (code != 0)
        {
            throw new InvalidOperationException("git rev-parse --show-prefix failed: " + prefix);
        }

        prefix = prefix.Trim();
        List<ExtensionMigrationIssue> issues = [];
        foreach (MigrationFragment fragment in fragments.OrderBy(static fragment => fragment.FileName, StringComparer.Ordinal))
        {
            string repositoryPath = prefix + fragment.FileName;
            (int status, byte[] blob) = await MigrationGit.RunAsync(directory, ["cat-file", "blob", upstream + ":" + repositoryPath], token).ConfigureAwait(false);
            byte[] local = await File.ReadAllBytesAsync(fragment.Path, token).ConfigureAwait(false);
            if (status != 0)
            {
                issues.Add(new ExtensionMigrationIssue(fragment.Path, fragment.FileName, ExtensionMigrationRule.UpstreamDivergence,
                    $"Fragment does not exist on `{upstream}` (`{repositoryPath}`); fragments on a release branch must keep the same filename as on `{upstream}`"));
            }
            else if (!Same(blob, local))
            {
                issues.Add(new ExtensionMigrationIssue(fragment.Path, fragment.FileName, ExtensionMigrationRule.UpstreamDivergence,
                    $"Fragment differs from `{upstream}` (`{repositoryPath}`); fragments sharing a filename with `{upstream}` must be byte-for-byte identical"));
            }
        }

        return issues;
    }

    private static bool Same(byte[] left, byte[] right) => left.AsSpan().SequenceEqual(right);

    private static async Task<(int Code, string Output)> GitAsync(string directory, IReadOnlyList<string> arguments, CancellationToken token)
    {
        (int code, byte[] output) = await MigrationGit.RunAsync(directory, arguments, token).ConfigureAwait(false);
        return (code, Encoding.UTF8.GetString(output));
    }
}

/// <summary>
/// Names a migration check, as pgrx reports it.
/// </summary>
/// <param name="Name">The rule's name.</param>
public sealed record ExtensionMigrationRule(string Name)
{
    /// <summary>
    /// Dependencies that form a cycle.
    /// </summary>
    public static ExtensionMigrationRule DagCycle { get; } = new("dag_cycle");

    /// <summary>
    /// A dependency that names no fragment.
    /// </summary>
    public static ExtensionMigrationRule UnresolvedDependency { get; } = new("unresolved_dependency");

    /// <summary>
    /// A fragment that touches another's object without declaring it.
    /// </summary>
    public static ExtensionMigrationRule UndeclaredDependency { get; } = new("undeclared_dependency");

    /// <summary>
    /// A fragment that mixes released and unreleased objects.
    /// </summary>
    public static ExtensionMigrationRule MixedObjects { get; } = new("mixed_objects");

    /// <summary>
    /// A fragment that differs from the upstream revision.
    /// </summary>
    public static ExtensionMigrationRule UpstreamDivergence { get; } = new("upstream_divergence");

    /// <summary>
    /// A released upgrade script that changed.
    /// </summary>
    public static ExtensionMigrationRule ReleasedScriptModified { get; } = new("released_script_modified");
}

/// <summary>
/// Reports one issue.
/// </summary>
/// <param name="File">The file the issue is in.</param>
/// <param name="FileName">The file's name.</param>
/// <param name="Rule">The check that found it.</param>
/// <param name="Message">What is wrong.</param>
public sealed record ExtensionMigrationIssue(string File, string FileName, ExtensionMigrationRule Rule, string Message);

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace Ankus.PgConfig;

/// <summary>
/// Describes the upgrade script that assembling the unreleased fragments writes, as pgrx's <c>migrate assemble</c> and
/// <c>info</c> plan it.
/// </summary>
public sealed class ExtensionMigrationPlan
{
    private ExtensionMigrationPlan(string extensionName, MigrationVersion previousVersion, MigrationVersion targetVersion, string outputFile,
        IReadOnlyList<MigrationFragment> fragments, string script)
    {
        ExtensionName = extensionName;
        Previous = previousVersion;
        Target = targetVersion;
        OutputFile = outputFile;
        Fragments = fragments;
        Script = script;
    }

    /// <summary>
    /// Gets the extension's name.
    /// </summary>
    public string ExtensionName { get; }

    /// <summary>
    /// Gets the release the script upgrades from.
    /// </summary>
    public string PreviousVersion => Previous.Label;

    /// <summary>
    /// Gets the version the script upgrades to.
    /// </summary>
    public string TargetVersion => Target.Label;

    /// <summary>
    /// Gets the script's path.
    /// </summary>
    public string OutputFile { get; }

    /// <summary>
    /// Gets the fragments' paths, in assembly order.
    /// </summary>
    public IReadOnlyList<string> FragmentPaths => [.. Fragments.Select(static fragment => fragment.Path)];

    /// <summary>
    /// Gets the fragments' file names, in assembly order.
    /// </summary>
    public IReadOnlyList<string> FragmentNames => [.. Fragments.Select(static fragment => fragment.FileName)];

    /// <summary>
    /// Gets the script's SQL.
    /// </summary>
    public string Script { get; }

    internal MigrationVersion Previous { get; }

    internal MigrationVersion Target { get; }

    internal IReadOnlyList<MigrationFragment> Fragments { get; }

    /// <summary>
    /// Plans the upgrade script, as pgrx's <c>migrate assemble</c> and <c>info</c> do.
    /// </summary>
    /// <param name="project">The project.</param>
    /// <param name="targetVersion">The version to upgrade to, or null for the extension's version when it is newer than every
    /// script in <c>sql/</c>, or else the next patch.</param>
    /// <param name="previousVersion">The release to upgrade from, or null for the latest in <c>sql/</c>.</param>
    /// <param name="outputDirectory">The directory for the script, or null for <c>sql/</c>.</param>
    /// <returns>The plan.</returns>
    /// <exception cref="InvalidOperationException">The versions or the fragments' dependencies don't allow a script.</exception>
    public static ExtensionMigrationPlan Create(ExtensionMigrationProject project, string? targetVersion = null, string? previousVersion = null,
        string? outputDirectory = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        return Build(project.Settings, targetVersion, previousVersion, outputDirectory);
    }

    /// <summary>
    /// Plans the upgrade script, as pgrx's <c>migrate assemble</c> and <c>info</c> do.
    /// </summary>
    /// <param name="project">The project's fragment settings.</param>
    /// <param name="targetVersion">The version to upgrade to, or null for the default.</param>
    /// <param name="previousVersion">The release to upgrade from, or null for the latest in <c>sql/</c>.</param>
    /// <param name="outputDirectory">The directory for the script, or null for <c>sql/</c>.</param>
    /// <returns>The plan.</returns>
    internal static ExtensionMigrationPlan Build(MigrationProject project, string? targetVersion, string? previousVersion, string? outputDirectory)
    {
        List<MigrationScript> scripts = MigrationScript.List(project.SqlDirectory, project.ExtensionName);
        MigrationVersion target = MigrationScript.ResolveTarget(scripts, targetVersion, project.Version);
        MigrationVersion previous = previousVersion is not null
            ? MigrationVersion.Parse(previousVersion.TrimStart('v')) ?? throw new ArgumentException($"'{previousVersion}' is not a version Ankus can order.")
            : scripts.Select(static script => script.Target).LastOrDefault(version => !version.IsPrerelease && version < target) ??
                (project.Version < target ? project.Version : throw new InvalidOperationException(
                    $"could not determine which release upgrades to '{target}': sql/ has no earlier upgrade script and the extension is at '{project.Version}'.\n" +
                    "Pass --prev-version <VERSION> with the release this script upgrades from."));
        if (previous >= target)
        {
            throw new InvalidOperationException($"the previous version '{previous}' must be older than the target '{target}'");
        }

        // A script ending at or before the previous release already shipped its fragments: they satisfy dependencies, and
        // assembling one again would apply it twice.
        MigrationShippedFragments shipped = MigrationShippedFragments.FromScripts(scripts.Where(script => script.Target <= previous));
        List<MigrationFragment> fragments = MigrationFragments.Load(project.UnreleasedDirectory);
        if (fragments.FirstOrDefault(fragment => shipped.ShippedIn(fragment.FileName) is not null) is MigrationFragment repeated)
        {
            throw new InvalidOperationException(
                $"{repeated.FileName} already shipped in {shipped.ShippedIn(repeated.FileName)}. Delete the fragment so it isn't applied twice.");
        }

        List<(MigrationFragment Fragment, MigrationDependency Dependency)> unresolved = MigrationFragments.Unresolved(fragments, shipped);
        if (unresolved.Count != 0)
        {
            throw new InvalidOperationException(
                $"unresolved migration fragment dependency (not found in {project.UnreleasedDirectory} or assembled scripts in sql/): " +
                string.Join(", ", unresolved.Select(static item => $"{item.Fragment.FileName} depends on {item.Dependency}")));
        }

        List<MigrationFragment> sorted = MigrationFragments.Sort(fragments);
        string output = Path.Join(outputDirectory is null ? project.SqlDirectory : Path.GetFullPath(outputDirectory),
            $"{project.ExtensionName}--{previous}--{target}.sql");
        return new ExtensionMigrationPlan(project.ExtensionName, previous, target, output, sorted,
            MigrationFragments.Assemble(project.ExtensionName, target.Label, sorted));
    }

    /// <summary>
    /// Formats the plan for reading.
    /// </summary>
    /// <returns>The text.</returns>
    public string ToText()
    {
        var text = new StringBuilder();
        text.Append("Extension: ").Append(ExtensionName).Append(" (").Append(Previous).Append(" -> ").Append(Target).Append(")\n");
        text.Append("Output: ").Append(OutputFile).Append('\n');
        if (Fragments.Count == 0)
        {
            return text.Append("Fragments: none (stub upgrade script)\n").ToString();
        }

        text.Append("Fragments (").Append(Fragments.Count).Append("):\n");
        foreach (MigrationFragment fragment in Fragments)
        {
            text.Append("  - ").Append(fragment.FileName).Append(" (id: ").Append(fragment.Id);
            if (fragment.Dependencies.Count != 0)
            {
                text.Append(", depends on: [").Append(string.Join(", ", fragment.Dependencies)).Append(']');
            }

            text.Append(")\n");
        }

        return text.ToString();
    }

    /// <summary>
    /// Formats the plan as JSON.
    /// </summary>
    /// <returns>The JSON.</returns>
    public string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream, new System.Text.Json.JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("extension_name", ExtensionName);
            writer.WriteString("prev_version", PreviousVersion);
            writer.WriteString("target_version", TargetVersion);
            writer.WriteString("output_file", OutputFile);
            writer.WriteBoolean("is_empty", Fragments.Count == 0);
            writer.WriteStartArray("fragments");
            foreach (MigrationFragment fragment in Fragments)
            {
                writer.WriteStartObject();
                writer.WriteString("id", fragment.Id.ToString());
                writer.WriteString("filename", fragment.FileName);
                writer.WriteString("path", fragment.Path);
                writer.WriteStartArray("dependencies");
                foreach (MigrationDependency dependency in fragment.Dependencies)
                {
                    writer.WriteStringValue(dependency.ToString());
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteString("script", Script);
            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(stream.ToArray()) + "\n";
    }
}

using System.CommandLine;
using System.Text;

namespace Ankus.Tool;

internal static partial class ToolCommand
{
    private static Command CreateMigrate()
    {
        var command = new Command("migrate", "Manage SQL migration fragments and upgrade scripts.");
        command.Subcommands.Add(CreateMigrateAssemble());
        command.Subcommands.Add(CreateMigrateInfo());
        command.Subcommands.Add(CreateMigrateCheck());
        return command;
    }

    private static Command CreateMigrateAssemble()
    {
        var command = new Command("assemble", "Assemble unreleased fragments into a versioned upgrade script in sql/.");
        var target = new Argument<string?>("target-version")
        {
            Description = "Version to upgrade to (default: the extension's version if it is newer than every script in sql/, or else the next patch).",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var previous = new Option<string?>("--prev-version") { Description = "Release to upgrade from (default: the latest release in sql/)." };
        var output = new Option<string?>("--output-dir") { Description = "Directory for the script (default: the project's sql/)." };
        var preserve = new Option<bool>("--preserve-fragments") { Description = "Keep the fragments instead of deleting them after assembly." };
        var allowEmpty = new Option<bool>("--allow-empty") { Description = "Assemble a stub upgrade script when there are no fragments." };
        var dryRun = new Option<bool>("--dry-run") { Description = "Show the plan without writing or deleting files." };
        var json = new Option<bool>("--json") { Description = "Print the plan as JSON." };
        command.Arguments.Add(target);
        command.Options.Add(previous);
        command.Options.Add(output);
        command.Options.Add(preserve);
        command.Options.Add(allowEmpty);
        command.Options.Add(dryRun);
        command.Options.Add(json);
        AddBuildOptions(command);
        command.SetAction(async (result, token) =>
        {
            MigrationProject project = await LoadMigrationProjectAsync(result, token);
            MigrationPlan plan = MigrationPlan.Build(project, result.GetValue(target), result.GetValue(previous), result.GetValue(output));
            if (result.GetValue(json))
            {
                Console.Write(plan.ToJson());
            }

            if (result.GetValue(dryRun))
            {
                if (!result.GetValue(json))
                {
                    Console.Write(plan.ToText());
                }

                return 0;
            }

            if (plan.Fragments.Count == 0 && !result.GetValue(allowEmpty))
            {
                throw new InvalidOperationException(
                    $"no unreleased SQL migration fragments found in {project.UnreleasedDirectory}. Pass --allow-empty to generate a stub upgrade script.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(plan.OutputFile)!);
            // CreateNew, so that the fragments a script was assembled from are never deleted after a race lost its script.
            try
            {
                await using var file = new FileStream(plan.OutputFile, FileMode.CreateNew, FileAccess.Write);
                await file.WriteAsync(Encoding.UTF8.GetBytes(plan.Script), token);
            }
            catch (IOException) when (File.Exists(plan.OutputFile))
            {
                throw new InvalidOperationException(
                    $"{plan.OutputFile} already exists, and assembling would replace it. Delete it first if you mean to rebuild it, or choose another target version.");
            }

            Console.WriteLine(plan.Fragments.Count == 0
                ? "Assembled a stub upgrade script, since there are no unreleased fragments."
                : $"Assembled {plan.Fragments.Count} SQL migration fragment(s) from {project.UnreleasedDirectory}:");
            foreach (MigrationFragment fragment in plan.Fragments)
            {
                Console.WriteLine("  - " + fragment.FileName);
            }

            Console.WriteLine("Saved the upgrade script to " + plan.OutputFile);
            if (result.GetValue(preserve))
            {
                Console.WriteLine("Kept the unreleased fragments in " + project.UnreleasedDirectory);
                return 0;
            }

            foreach (MigrationFragment fragment in plan.Fragments)
            {
                File.Delete(fragment.Path);
                Console.WriteLine("Removed the assembled fragment " + fragment.FileName);
            }

            return 0;
        });
        return command;
    }

    private static Command CreateMigrateInfo()
    {
        var command = new Command("info", "Show the upgrade script that assembling the unreleased fragments would write.");
        var target = new Argument<string?>("target-version") { Description = "Version to upgrade to.", Arity = ArgumentArity.ZeroOrOne };
        var previous = new Option<string?>("--prev-version") { Description = "Release to upgrade from (default: the latest release in sql/)." };
        var output = new Option<string?>("--output-dir") { Description = "Directory for the script (default: the project's sql/)." };
        var json = new Option<bool>("--json") { Description = "Print the plan as JSON." };
        command.Arguments.Add(target);
        command.Options.Add(previous);
        command.Options.Add(output);
        command.Options.Add(json);
        AddBuildOptions(command);
        command.SetAction(async (result, token) =>
        {
            MigrationProject project = await LoadMigrationProjectAsync(result, token);
            MigrationPlan plan = MigrationPlan.Build(project, result.GetValue(target), result.GetValue(previous), result.GetValue(output));
            Console.Write(result.GetValue(json) ? plan.ToJson() : plan.ToText());
            return 0;
        });
        return command;
    }

    private static Command CreateMigrateCheck()
    {
        var command = new Command("check", "Check unreleased fragments and released upgrade scripts.");
        command.Aliases.Add("lint");
        var baseReference = new Option<string?>("--base")
        {
            Description = "Check only fragments changed since this Git revision, and reject edits to its upgrade scripts in sql/.",
        };
        baseReference.Aliases.Add("--diff");
        var upstream = new Option<string?>("--upstream") { Description = "Require every fragment to exist byte for byte on this Git revision." };
        var denyMixed = new Option<bool>("--deny-mixed-objects")
        {
            Description = "Reject a fragment that touches released and unreleased objects, or unreleased objects of several fragments.",
        };
        var format = new Option<string>("--format") { Description = "Output format.", DefaultValueFactory = _ => "text" };
        format.AcceptOnlyFromAmong("text", "json", "github");
        command.Options.Add(baseReference);
        command.Options.Add(upstream);
        command.Options.Add(denyMixed);
        command.Options.Add(format);
        AddBuildOptions(command);
        command.SetAction(async (result, token) =>
        {
            MigrationProject project = await LoadMigrationProjectAsync(result, token);
            List<MigrationIssue> issues = await MigrationCheck.RunAsync(project, result.GetValue(baseReference), result.GetValue(upstream),
                result.GetValue(denyMixed), token);
            string selected = result.GetValue(format)!;
            if (issues.Count != 0 || selected == "json")
            {
                Console.Write(MigrationCheck.Render(issues, selected));
            }

            if (issues.Count == 0 && selected == "text")
            {
                Console.WriteLine("No migration fragment issues found.");
            }

            return issues.Count == 0 ? 0 : 1;
        });
        return command;
    }

    /// <summary>
    /// Adds the options that choose how an installing command treats unreleased fragments.
    /// </summary>
    private static void AddFragmentOptions(Command command, bool package = false)
    {
        command.Options.Add(new Option<bool>("--no-assemble-unreleased") { Description = "Leave unreleased SQL migration fragments out." });
        if (package)
        {
            command.Options.Add(new Option<bool>("--assemble-unreleased")
            {
                Description = "Assemble unreleased SQL migration fragments into a temporary upgrade script instead of refusing to package them.",
            });
        }
    }

    /// <summary>
    /// Writes the temporary files for unreleased fragments beside a fresh publication.
    /// </summary>
    private static Task<MigrationEphemeral?> PrepareFragmentsAsync(ParseResult result, ExtensionSelection selection, string output, CancellationToken token,
        bool package = false)
    {
        bool skip = result.GetValue<bool>("--no-assemble-unreleased");
        bool assemble = package && result.GetValue<bool>("--assemble-unreleased");
        if (skip && assemble)
        {
            throw new ArgumentException("Use either --assemble-unreleased or --no-assemble-unreleased.");
        }

        MigrationFragmentMode mode = skip ? MigrationFragmentMode.Skip : package && !assemble ? MigrationFragmentMode.Disallow : MigrationFragmentMode.Assemble;
        return MigrationEphemeral.PrepareAsync(selection.Project, selection.Configuration, selection.Properties, output, mode, token);
    }

    private static async Task<MigrationProject> LoadMigrationProjectAsync(ParseResult result, CancellationToken token)
    {
        string configuration = GetConfiguration(result);
        Dictionary<string, string> properties = BuildProperties(result);
        string project = await ExtensionBuilder.ResolveProjectAsync(result.GetValue<string?>("--project"), configuration, token, properties);
        return await MigrationProject.LoadAsync(project, configuration, properties, token);
    }
}

/// <summary>
/// Describes the upgrade script that assembling the unreleased fragments writes.
/// </summary>
/// <param name="ExtensionName">The extension's name.</param>
/// <param name="PreviousVersion">The release the script upgrades from.</param>
/// <param name="TargetVersion">The version it upgrades to.</param>
/// <param name="OutputFile">The script's path.</param>
/// <param name="Fragments">The fragments, in assembly order.</param>
/// <param name="Script">The script's SQL.</param>
internal sealed record MigrationPlan(string ExtensionName, MigrationVersion PreviousVersion, MigrationVersion TargetVersion, string OutputFile,
    IReadOnlyList<MigrationFragment> Fragments, string Script)
{
    /// <summary>
    /// Plans the upgrade script, as pgrx's <c>migrate assemble</c> and <c>info</c> do.
    /// </summary>
    /// <param name="project">The project's fragment settings.</param>
    /// <param name="targetVersion">The version to upgrade to, or null for the default.</param>
    /// <param name="previousVersion">The release to upgrade from, or null for the latest in <c>sql/</c>.</param>
    /// <param name="outputDirectory">The directory for the script, or null for <c>sql/</c>.</param>
    /// <returns>The plan.</returns>
    internal static MigrationPlan Build(MigrationProject project, string? targetVersion, string? previousVersion, string? outputDirectory)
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
        return new MigrationPlan(project.ExtensionName, previous, target, output, sorted,
            MigrationFragments.Assemble(project.ExtensionName, target.Label, sorted));
    }

    /// <summary>
    /// Formats the plan for reading.
    /// </summary>
    /// <returns>The text.</returns>
    internal string ToText()
    {
        var text = new StringBuilder();
        text.Append("Extension: ").Append(ExtensionName).Append(" (").Append(PreviousVersion).Append(" -> ").Append(TargetVersion).Append(")\n");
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
    internal string ToJson()
    {
        using var stream = new MemoryStream();
        using (var writer = new System.Text.Json.Utf8JsonWriter(stream, new System.Text.Json.JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartObject();
            writer.WriteString("extension_name", ExtensionName);
            writer.WriteString("prev_version", PreviousVersion.Label);
            writer.WriteString("target_version", TargetVersion.Label);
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

using System.CommandLine;
using System.Text;
using Ankus.PgConfig;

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
            ExtensionMigrationProject project = await LoadMigrationProjectAsync(result, token);
            ExtensionMigrationPlan plan = ExtensionMigrationPlan.Create(project, result.GetValue(target), result.GetValue(previous), result.GetValue(output));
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

            if (plan.FragmentNames.Count == 0 && !result.GetValue(allowEmpty))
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

            Console.WriteLine(plan.FragmentNames.Count == 0
                ? "Assembled a stub upgrade script, since there are no unreleased fragments."
                : $"Assembled {plan.FragmentNames.Count} SQL migration fragment(s) from {project.UnreleasedDirectory}:");
            foreach (string name in plan.FragmentNames)
            {
                Console.WriteLine("  - " + name);
            }

            Console.WriteLine("Saved the upgrade script to " + plan.OutputFile);
            if (result.GetValue(preserve))
            {
                Console.WriteLine("Kept the unreleased fragments in " + project.UnreleasedDirectory);
                return 0;
            }

            foreach (string path in plan.FragmentPaths)
            {
                File.Delete(path);
                Console.WriteLine("Removed the assembled fragment " + Path.GetFileName(path));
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
            ExtensionMigrationProject project = await LoadMigrationProjectAsync(result, token);
            ExtensionMigrationPlan plan = ExtensionMigrationPlan.Create(project, result.GetValue(target), result.GetValue(previous), result.GetValue(output));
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
            ExtensionMigrationProject project = await LoadMigrationProjectAsync(result, token);
            IReadOnlyList<ExtensionMigrationIssue> issues = await ExtensionMigrationChecks.RunAsync(project, result.GetValue(baseReference), result.GetValue(upstream),
                result.GetValue(denyMixed), token);
            string selected = result.GetValue(format)!;
            if (issues.Count != 0 || selected == "json")
            {
                Console.Write(ExtensionMigrationChecks.Render(issues, selected));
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
    private static Task<ExtensionUnreleasedFiles?> PrepareFragmentsAsync(ParseResult result, ExtensionSelection selection, string output, CancellationToken token,
        bool package = false)
    {
        bool skip = result.GetValue<bool>("--no-assemble-unreleased");
        bool assemble = package && result.GetValue<bool>("--assemble-unreleased");
        if (skip && assemble)
        {
            throw new ArgumentException("Use either --assemble-unreleased or --no-assemble-unreleased.");
        }

        ExtensionFragmentMode mode = skip ? ExtensionFragmentMode.Skip : package && !assemble ? ExtensionFragmentMode.Disallow : ExtensionFragmentMode.Assemble;
        return MigrationProjects.PrepareAsync(selection.Project, selection.Configuration, selection.Properties, output, mode, token);
    }

    private static async Task<ExtensionMigrationProject> LoadMigrationProjectAsync(ParseResult result, CancellationToken token)
    {
        string configuration = GetConfiguration(result);
        Dictionary<string, string> properties = BuildProperties(result);
        string project = await ExtensionBuilder.ResolveProjectAsync(result.GetValue<string?>("--project"), configuration, token, properties);
        return await MigrationProjects.LoadAsync(project, configuration, properties, token);
    }
}

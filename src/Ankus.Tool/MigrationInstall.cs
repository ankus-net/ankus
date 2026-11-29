using System.Text;
using Ankus.PgConfig;

namespace Ankus.Tool;

/// <summary>
/// Says how an installing command treats unreleased migration fragments, as pgrx's commands do.
/// </summary>
internal enum MigrationFragmentMode
{
    /// <summary>
    /// Assemble them into a temporary upgrade script, as <c>install</c>, <c>run</c>, <c>regress</c> and <c>bench</c> do.
    /// </summary>
    Assemble,

    /// <summary>
    /// Refuse to continue if any exist, as <c>package</c> does by default.
    /// </summary>
    Disallow,

    /// <summary>
    /// Leave them out.
    /// </summary>
    Skip,
}

/// <summary>
/// Lists the temporary files an installation adds for unreleased fragments: an upgrade script to a temporary version, that
/// version's base schema, and a control file whose <c>default_version</c> is that version.
/// </summary>
/// <param name="ExtensionName">The extension's name, whose earlier temporary files the installation removes.</param>
/// <param name="Scripts">The SQL files to install beside the extension's scripts.</param>
/// <param name="Control">A control file to install instead of the published one, or null.</param>
internal sealed record MigrationEphemeral(string ExtensionName, IReadOnlyList<string> Scripts, string? Control)
{
    /// <summary>
    /// Begins every file assembled for an installation only, which is how a later installation tells it from a released one.
    /// </summary>
    internal const string Marker = "-- Ephemeral: assembled by Ankus from unreleased SQL fragments.\n";

    /// <summary>
    /// Plans the temporary files for a publication, as pgrx's <c>plan_unreleased_fragments</c> does, and writes them beside
    /// it.
    /// </summary>
    /// <param name="project">The extension project.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="properties">Global properties for evaluating the project.</param>
    /// <param name="publication">The publish directory.</param>
    /// <param name="mode">How unreleased fragments are treated.</param>
    /// <param name="token">Cancels evaluation.</param>
    /// <returns>The files to install, none when the installation only removes earlier temporary files, or null when the
    /// project hasn't opted in.</returns>
    internal static async Task<MigrationEphemeral?> PrepareAsync(string project, string configuration, IReadOnlyDictionary<string, string>? properties,
        string publication, MigrationFragmentMode mode, CancellationToken token)
    {
        if (await MigrationProject.TryLoadAsync(project, configuration, properties, token) is not MigrationProject settings)
        {
            return null;
        }

        var none = new MigrationEphemeral(settings.ExtensionName, [], null);
        if (mode == MigrationFragmentMode.Skip)
        {
            return none;
        }

        List<MigrationScript> scripts = MigrationScript.List(settings.SqlDirectory, settings.ExtensionName);
        List<MigrationFragment> fragments = MigrationFragments.Load(settings.UnreleasedDirectory);

        // Fragments already in a script for the latest version, such as ones kept with --preserve-fragments, would put the
        // same SQL on the update path twice.
        if (scripts.Count != 0)
        {
            MigrationShippedFragments latest = MigrationShippedFragments.FromScripts(scripts.Where(script => script.Target == scripts[^1].Target));
            fragments.RemoveAll(fragment => latest.ShippedIn(fragment.FileName) is not null);
        }

        if (fragments.Count == 0)
        {
            return none;
        }

        if (mode == MigrationFragmentMode.Disallow)
        {
            throw new InvalidOperationException($"found unreleased SQL migration fragments in {settings.UnreleasedDirectory}.\n" +
                "Run `ankus migrate assemble` before packaging for release, pass --assemble-unreleased to include them, or pass " +
                "--no-assemble-unreleased to leave them out.");
        }

        MigrationShippedFragments shipped = MigrationShippedFragments.FromScripts(scripts);
        List<(MigrationFragment Fragment, MigrationDependency Dependency)> unresolved = MigrationFragments.Unresolved(fragments, shipped);
        if (unresolved.Count != 0)
        {
            throw new InvalidOperationException(
                $"unresolved migration fragment dependency (not found in {settings.UnreleasedDirectory} or assembled scripts in sql/): " +
                string.Join(", ", unresolved.Select(static item => $"{item.Fragment.FileName} depends on {item.Dependency}")));
        }

        List<MigrationFragment> sorted = MigrationFragments.Sort(fragments);
        MigrationVersion current = settings.Version;
        (MigrationVersion previous, MigrationVersion target) = scripts.Count != 0
            ? (scripts[^1].Target, current > scripts[^1].Target ? current : scripts[^1].Target.NextPatch())
            : (current, current.NextPatch());
        PublishedExtension manifest = PublishedExtension.Read(publication);
        string directory = Path.Join(publication, "ankus-unreleased");
        if (Directory.Exists(directory))
        {
            Directory.Delete(directory, recursive: true);
        }

        Directory.CreateDirectory(directory);
        string name = settings.ExtensionName;
        string script = Path.Join(directory, $"{name}--{previous}--{target}.sql");
        string content = MigrationFragments.Assemble(name, target.Label, sorted);

        // A released script gets these when it is published.
        content = content.Replace("@EXTENSION_VERSION@", current.Label, StringComparison.Ordinal);
        if (content.Contains("@GIT_HASH@", StringComparison.Ordinal))
        {
            content = content.Replace("@GIT_HASH@", await GitHashAsync(settings.ProjectDirectory, token), StringComparison.Ordinal);
        }

        await File.WriteAllTextAsync(script, Marker + content, new UTF8Encoding(false), token);
        Console.WriteLine($"Assembling unreleased fragments for {previous} -> {target} into {Path.GetFileName(script)}");
        if (current == target)
        {
            return new MigrationEphemeral(name, [script], null);
        }

        // Without a base schema of its own, CREATE EXTENSION would install the current version and then run the upgrade
        // script on top of it, whose objects the generated schema already has.
        string schema = Path.Join(directory, $"{name}--{target}.sql");
        await File.WriteAllTextAsync(schema, Marker + await File.ReadAllTextAsync(Path.Join(publication, "extension", manifest.Sql), token),
            new UTF8Encoding(false), token);
        string control = Path.Join(directory, manifest.Control);
        await File.WriteAllTextAsync(control, SetDefaultVersion(await File.ReadAllTextAsync(Path.Join(publication, "extension", manifest.Control), token),
            target.Label), new UTF8Encoding(false), token);
        Console.WriteLine($"Installing the base schema for {target} as {Path.GetFileName(schema)}, with default_version = '{target}'");
        return new MigrationEphemeral(name, [script, schema], control);
    }

    /// <summary>
    /// Lists the temporary files an earlier installation left in a script directory.
    /// </summary>
    /// <param name="directory">The script directory.</param>
    /// <returns>Their paths.</returns>
    internal List<string> FindEarlier(string directory)
    {
        List<string> found = [];
        if (!Directory.Exists(directory))
        {
            return found;
        }

        byte[] marker = Encoding.UTF8.GetBytes(Marker);
        foreach (string path in Directory.EnumerateFiles(directory, ExtensionName + "--*.sql"))
        {
            byte[] head = new byte[marker.Length];
            using FileStream stream = File.OpenRead(path);
            if (stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && head.AsSpan().SequenceEqual(marker))
            {
                found.Add(path);
            }
        }

        return found;
    }

    private static string SetDefaultVersion(string control, string version)
    {
        var lines = new List<string>();
        bool replaced = false;
        foreach (string line in control.Split('\n'))
        {
            if (line.TrimStart().StartsWith("default_version", StringComparison.Ordinal))
            {
                lines.Add($"default_version = '{version}'");
                replaced = true;
            }
            else
            {
                lines.Add(line);
            }
        }

        if (!replaced)
        {
            lines.Insert(0, $"default_version = '{version}'");
        }

        return string.Join('\n', lines);
    }

    private static async Task<string> GitHashAsync(string directory, CancellationToken token)
    {
        using var output = new MemoryStream();
        int code = await ToolProcess.RunAsync("git", ["-C", directory, "rev-parse", "--verify", "HEAD"], token, outputStream: output);
        return code == 0 ? Encoding.UTF8.GetString(output.ToArray()).Trim()
            : throw new InvalidOperationException("An unreleased fragment uses @GIT_HASH@, which needs the project's Git commit.");
    }
}

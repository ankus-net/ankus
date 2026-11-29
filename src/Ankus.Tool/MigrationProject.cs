namespace Ankus.Tool;

/// <summary>
/// Holds what the migration commands need from a project that opted into SQL migration fragments by setting
/// <c>AnkusUnreleasedSqlDirectory</c>, as a pgrx package sets <c>unreleased-sql-dir</c>.
/// </summary>
/// <param name="ProjectDirectory">The project's directory.</param>
/// <param name="ExtensionName">The extension's name.</param>
/// <param name="Version">The extension's version, from <c>AnkusExtensionVersion</c> or <c>Version</c>.</param>
/// <param name="SqlDirectory">The <c>sql/</c> directory that holds upgrade scripts.</param>
/// <param name="UnreleasedDirectory">The directory of unreleased fragments.</param>
internal sealed record MigrationProject(string ProjectDirectory, string ExtensionName, MigrationVersion Version, string SqlDirectory,
    string UnreleasedDirectory)
{
    /// <summary>
    /// Gets the MSBuild property that enables fragments.
    /// </summary>
    internal const string Property = "AnkusUnreleasedSqlDirectory";

    /// <summary>
    /// Evaluates the project, or returns null when it hasn't opted in.
    /// </summary>
    /// <param name="project">The project file.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="properties">Global properties for the evaluation.</param>
    /// <param name="token">Cancels evaluation.</param>
    /// <returns>The project's settings, or null.</returns>
    internal static async Task<MigrationProject?> TryLoadAsync(string project, string configuration, IReadOnlyDictionary<string, string>? properties,
        CancellationToken token)
    {
        IReadOnlyDictionary<string, string> values = await ExtensionBuilder.GetPropertiesAsync(project, configuration,
            ["AnkusExtensionName", "TargetName", "AnkusExtensionVersion", "Version", Property, "MSBuildProjectDirectory"], token, properties);
        if (values[Property].Length == 0)
        {
            return null;
        }

        string name = values["AnkusExtensionName"].Length != 0
            ? values["AnkusExtensionName"] : values["TargetName"].ToLowerInvariant().Replace('.', '_');
        string label = values["AnkusExtensionVersion"].Length != 0 ? values["AnkusExtensionVersion"] : values["Version"];
        MigrationVersion version = MigrationVersion.Parse(label) ??
            throw new InvalidOperationException($"The extension version '{label}' is not one Ankus can order for migration fragments.");
        string directory = values["MSBuildProjectDirectory"];
        return new MigrationProject(directory, name, version, Path.Join(directory, "sql"), Path.GetFullPath(Path.Join(directory, values[Property])));
    }

    /// <summary>
    /// Evaluates a project that must have opted in.
    /// </summary>
    /// <param name="project">The project file.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="properties">Global properties for the evaluation.</param>
    /// <param name="token">Cancels evaluation.</param>
    /// <returns>The project's settings.</returns>
    /// <exception cref="InvalidOperationException">The project hasn't opted in.</exception>
    internal static async Task<MigrationProject> LoadAsync(string project, string configuration, IReadOnlyDictionary<string, string>? properties,
        CancellationToken token)
        => await TryLoadAsync(project, configuration, properties, token) ?? throw new InvalidOperationException(
            $"SQL migration fragments are not enabled for this project. To opt in, add this to {Path.GetFileName(project)}:\n\n" +
            $"<PropertyGroup>\n  <{Property}>sql/unreleased</{Property}>\n</PropertyGroup>");
}

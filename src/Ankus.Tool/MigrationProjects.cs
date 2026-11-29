using Ankus.PgConfig;

namespace Ankus.Tool;

/// <summary>
/// Evaluates a project's migration fragment settings with MSBuild.
/// </summary>
internal static class MigrationProjects
{
    /// <summary>
    /// Evaluates the project, or returns null when it hasn't opted in.
    /// </summary>
    /// <param name="project">The project file.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="properties">Global properties for the evaluation.</param>
    /// <param name="token">Cancels evaluation.</param>
    /// <returns>The project's settings, or null.</returns>
    internal static async Task<ExtensionMigrationProject?> TryLoadAsync(string project, string configuration, IReadOnlyDictionary<string, string>? properties,
        CancellationToken token)
    {
        IReadOnlyDictionary<string, string> values = await ExtensionBuilder.GetPropertiesAsync(project, configuration,
            ["AnkusExtensionName", "TargetName", "AnkusExtensionVersion", "Version", ExtensionMigrationProject.PropertyName, "MSBuildProjectDirectory"], token, properties);
        if (values[ExtensionMigrationProject.PropertyName].Length == 0)
        {
            return null;
        }

        string name = values["AnkusExtensionName"].Length != 0
            ? values["AnkusExtensionName"] : values["TargetName"].ToLowerInvariant().Replace('.', '_');
        string label = values["AnkusExtensionVersion"].Length != 0 ? values["AnkusExtensionVersion"] : values["Version"];
        string directory = values["MSBuildProjectDirectory"];
        return new ExtensionMigrationProject(directory, name, label, values[ExtensionMigrationProject.PropertyName]);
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
    internal static async Task<ExtensionMigrationProject> LoadAsync(string project, string configuration, IReadOnlyDictionary<string, string>? properties,
        CancellationToken token)
        => await TryLoadAsync(project, configuration, properties, token) ?? throw new InvalidOperationException(
            $"SQL migration fragments are not enabled for this project. To opt in, add this to {Path.GetFileName(project)}:\n\n" +
            $"<PropertyGroup>\n  <{ExtensionMigrationProject.PropertyName}>sql/unreleased</{ExtensionMigrationProject.PropertyName}>\n</PropertyGroup>");

    /// <summary>
    /// Evaluates the project and writes the temporary files for unreleased fragments beside its publication.
    /// </summary>
    /// <param name="project">The extension project.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="properties">Global properties for evaluating the project.</param>
    /// <param name="publication">The publish directory.</param>
    /// <param name="mode">How unreleased fragments are treated.</param>
    /// <param name="token">Cancels evaluation.</param>
    /// <returns>The files to install, or null when the project hasn't opted in.</returns>
    internal static async Task<ExtensionUnreleasedFiles?> PrepareAsync(string project, string configuration, IReadOnlyDictionary<string, string>? properties,
        string publication, ExtensionFragmentMode mode, CancellationToken token)
        => await TryLoadAsync(project, configuration, properties, token) is ExtensionMigrationProject settings
            ? await ExtensionUnreleasedFiles.WriteAsync(settings, publication, mode, Console.WriteLine, token)
            : null;
}

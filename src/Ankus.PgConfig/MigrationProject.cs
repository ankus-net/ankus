using System.IO;

namespace Ankus.PgConfig;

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
    /// Creates the settings of an extension project's directory.
    /// </summary>
    /// <param name="directory">The project's directory.</param>
    /// <param name="name">The extension's name.</param>
    /// <param name="version">The extension's version.</param>
    /// <param name="unreleased">The unreleased directory, relative to the project.</param>
    /// <returns>The settings.</returns>
    internal static MigrationProject Create(string directory, string name, MigrationVersion version, string unreleased)
        => new(directory, name, version, Path.Join(directory, "sql"), Path.GetFullPath(Path.Join(directory, unreleased)));
}

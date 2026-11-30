using System;

namespace Ankus.PgConfig;

/// <summary>
/// Describes an extension project that keeps its upgrade SQL as migration fragments, one file per change in an unreleased
/// directory, as a pgrx package that sets <c>unreleased-sql-dir</c> does.
/// </summary>
public sealed class ExtensionMigrationProject
{
    /// <summary>
    /// Gets the MSBuild property that enables fragments and names their directory.
    /// </summary>
    public const string PropertyName = MigrationProject.Property;

    /// <summary>
    /// Describes a project.
    /// </summary>
    /// <param name="projectDirectory">The project's directory, whose <c>sql/</c> holds upgrade scripts.</param>
    /// <param name="extensionName">The extension's name.</param>
    /// <param name="version">The extension's version.</param>
    /// <param name="unreleasedDirectory">The directory of unreleased fragments, relative to the project.</param>
    /// <exception cref="ArgumentException">An argument is blank, or the version isn't one that can be ordered.</exception>
    public ExtensionMigrationProject(string projectDirectory, string extensionName, string version, string unreleasedDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionName);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(unreleasedDirectory);
        MigrationVersion parsed = MigrationVersion.Parse(version) ??
            throw new ArgumentException($"The extension version '{version}' is not one Ankus can order for migration fragments.", nameof(version));
        Settings = MigrationProject.Create(projectDirectory, extensionName, parsed, unreleasedDirectory);
    }

    /// <summary>
    /// Gets the project's directory.
    /// </summary>
    public string ProjectDirectory => Settings.ProjectDirectory;

    /// <summary>
    /// Gets the extension's name.
    /// </summary>
    public string ExtensionName => Settings.ExtensionName;

    /// <summary>
    /// Gets the extension's version.
    /// </summary>
    public string Version => Settings.Version.Label;

    /// <summary>
    /// Gets the directory that holds released upgrade scripts.
    /// </summary>
    public string SqlDirectory => Settings.SqlDirectory;

    /// <summary>
    /// Gets the directory of unreleased fragments.
    /// </summary>
    public string UnreleasedDirectory => Settings.UnreleasedDirectory;

    /// <summary>
    /// Gets the settings the fragment code works with.
    /// </summary>
    internal MigrationProject Settings { get; }
}

namespace Ankus.Testing;

/// <summary>
/// Reports what <c>pg_upgrade --check</c> found.
/// </summary>
/// <param name="succeeded">Whether <c>pg_upgrade</c> exited with status zero.</param>
/// <param name="output">The tool's output and the files it wrote about problems.</param>
public sealed class PostgresTestUpgradeReport(bool succeeded, string output)
{
    /// <summary>
    /// Gets whether <c>pg_upgrade</c> exited with status zero, which for <c>--check</c> means the clusters are compatible.
    /// </summary>
    public bool Succeeded { get; } = succeeded;

    /// <summary>
    /// Gets the tool's standard output and error, followed, when it failed, by each text and log file it left, such as
    /// the list of objects a failed check names, under a line with the file's path.
    /// </summary>
    public string Output { get; } = output;
}

namespace Ankus.TestExtension;

/// <summary>
/// Checks which threads may reach PostgreSQL, as pgrx's <c>assert_active_thread()</c> and <c>check_for_interrupts()</c> tests do.
/// </summary>
public static class BackendThreadFunctions
{
    /// <summary>
    /// Reports the backend-thread checks on the backend thread and on a thread this call starts.
    /// </summary>
    /// <returns>Whether each thread is active and what the assertion and an interrupt check did on the other thread.</returns>
    [PgFunction]
    public static string OffThreadBackendAccess()
    {
        bool backend = PgBackendThread.IsActive;
        PgBackendThread.AssertActive();
        PgInterrupts.Check();
        string other = string.Empty;
        var thread = new Thread(() => other = PgBackendThread.IsActive + "|" + Describe(PgBackendThread.AssertActive) + "|" +
            Describe(PgInterrupts.Check));
        thread.Start();
        thread.Join();
        return backend + "|" + other;
    }

    private static string Describe(Action action)
    {
        try
        {
            action();
            return "ran";
        }
        catch (InvalidOperationException error)
        {
            return error.Message;
        }
    }
}

/// <summary>
/// Reads the versions generated into this extension, as pgrx's <c>extversion!()</c> and <c>pkgversion!()</c> return them.
/// </summary>
public static class ExtensionVersionFunctions
{
    /// <summary>
    /// Returns the generated extension and package versions.
    /// </summary>
    /// <returns>The extension version and the package version.</returns>
    [PgFunction]
    public static string GeneratedExtensionVersions() => Ankus.Generated.PgExtensionInfo.Version + "|" + Ankus.Generated.PgExtensionInfo.PackageVersion;
}

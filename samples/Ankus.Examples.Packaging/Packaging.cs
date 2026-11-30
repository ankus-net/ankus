namespace Ankus.Examples.Packaging;

/// <summary>
/// Holds the one function the packages install.
/// </summary>
public static class Packaging
{
    /// <summary>
    /// Says hello.
    /// </summary>
    /// <returns>The greeting.</returns>
    [PgFunction]
    public static string HelloPackaging() => "Hello, packaging";
}

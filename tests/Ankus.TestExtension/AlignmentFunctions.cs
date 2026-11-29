namespace Ankus.TestExtension;

/// <summary>
/// Reports PgAlign's constants and rounding in the native fixture's format, for comparison with the server's macros.
/// </summary>
public static class AlignmentFunctions
{
    /// <summary>
    /// Returns PgAlign's constants and each rounding helper applied to a length.
    /// </summary>
    /// <param name="length">The length to round.</param>
    /// <returns>The values in the order the native fixture reports them.</returns>
    [PgFunction]
    public static string ManagedAlignment(long length)
    {
        nuint value = checked((nuint)length);
        return string.Join("|", PgAlign.ShortAlignment, PgAlign.IntAlignment, PgAlign.DoubleAlignment, PgAlign.MaximumAlignment, PgAlign.BufferAlignment,
            PgAlign.TypeAlign(16, value), PgAlign.TypeAlignDown(16, value), PgAlign.ShortAlign(value), PgAlign.IntAlign(value),
            PgAlign.DoubleAlign(value), PgAlign.MaxAlign(value), PgAlign.MaxAlignDown(value), PgAlign.BufferAlign(value));
    }
}

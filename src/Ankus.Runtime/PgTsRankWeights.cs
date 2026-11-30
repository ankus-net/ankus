namespace Ankus;

/// <summary>
/// Weighs each position label when ranking. PostgreSQL raises an error for a weight above 1 and uses the default for a
/// negative one.
/// </summary>
/// <param name="A">The weight of positions labeled A.</param>
/// <param name="B">The weight of positions labeled B.</param>
/// <param name="C">The weight of positions labeled C.</param>
/// <param name="D">The weight of positions labeled D or unlabeled.</param>
public readonly record struct PgTsRankWeights(float A, float B, float C, float D)
{
    /// <summary>
    /// Gets PostgreSQL's default weights: 1, 0.4, 0.2 and 0.1.
    /// </summary>
    public static PgTsRankWeights Default => new(1.0f, 0.4f, 0.2f, 0.1f);

    /// <summary>
    /// Lists the weights as <c>ts_rank</c> takes them, from D to A.
    /// </summary>
    internal float[] ToArray() => [D, C, B, A];
}

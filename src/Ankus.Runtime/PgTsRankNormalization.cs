using System;

namespace Ankus;

/// <summary>
/// Normalizes a rank by document length, as the <c>normalization</c> argument of <c>ts_rank</c> does.
/// </summary>
[Flags]
public enum PgTsRankNormalization
{
    /// <summary>
    /// Ignores the document length.
    /// </summary>
    None = 0,

    /// <summary>
    /// Divides the rank by 1 + the logarithm of the document length.
    /// </summary>
    LogLength = 1,

    /// <summary>
    /// Divides the rank by the document length.
    /// </summary>
    Length = 2,

    /// <summary>
    /// Divides the rank by the mean harmonic distance between extents; only cover density ranking uses it.
    /// </summary>
    MeanDistance = 4,

    /// <summary>
    /// Divides the rank by the number of unique words in the document.
    /// </summary>
    UniqueWords = 8,

    /// <summary>
    /// Divides the rank by 1 + the logarithm of the number of unique words in the document.
    /// </summary>
    LogUniqueWords = 16,

    /// <summary>
    /// Divides the rank by itself + 1.
    /// </summary>
    RankPlusOne = 32,
}

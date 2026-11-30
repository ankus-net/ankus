using System;

namespace Ankus;

/// <summary>
/// Restricts a tsquery operand to positions with certain labels, as <c>'word':AB</c> does.
/// </summary>
[Flags]
public enum PgTsWeights : byte
{
    /// <summary>
    /// No restriction: the operand matches positions with any label.
    /// </summary>
    None = 0,

    /// <summary>
    /// Matches positions labeled <see cref="PgTsWeight.D"/>.
    /// </summary>
    D = 1,

    /// <summary>
    /// Matches positions labeled <see cref="PgTsWeight.C"/>.
    /// </summary>
    C = 2,

    /// <summary>
    /// Matches positions labeled <see cref="PgTsWeight.B"/>.
    /// </summary>
    B = 4,

    /// <summary>
    /// Matches positions labeled <see cref="PgTsWeight.A"/>.
    /// </summary>
    A = 8,
}

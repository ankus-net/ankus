namespace Ankus;

/// <summary>
/// Identifies a tsquery operator.
/// </summary>
public enum PgTsOperator : byte
{
    /// <summary>
    /// <c>!</c>, with one operand.
    /// </summary>
    Not = 1,

    /// <summary>
    /// <c>&amp;</c>, with two operands.
    /// </summary>
    And = 2,

    /// <summary>
    /// <c>|</c>, with two operands.
    /// </summary>
    Or = 3,

    /// <summary>
    /// <c>&lt;N&gt;</c>, with two operands; <c>&lt;-&gt;</c> has distance 1.
    /// </summary>
    Phrase = 4,
}

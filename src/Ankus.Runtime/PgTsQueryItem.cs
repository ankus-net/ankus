namespace Ankus;

/// <summary>
/// Holds one item of a tsquery in stored prefix order: a lexeme operand or an operator.
/// </summary>
public sealed class PgTsQueryItem
{
    internal PgTsQueryItem(string operand, PgTsWeights weights, bool isPrefix)
    {
        Operand = operand;
        Weights = weights;
        IsPrefix = isPrefix;
    }

    internal PgTsQueryItem(PgTsOperator @operator, ushort distance)
    {
        Operator = @operator;
        Distance = distance;
    }

    /// <summary>
    /// Gets whether this item is a lexeme operand.
    /// </summary>
    public bool IsOperand => Operand is not null;

    /// <summary>
    /// Gets the operand's lexeme, or null for an operator.
    /// </summary>
    public string? Operand { get; }

    /// <summary>
    /// Gets the labels an operand's positions must have, or <see cref="PgTsWeights.None"/> for any.
    /// </summary>
    public PgTsWeights Weights { get; }

    /// <summary>
    /// Gets whether an operand matches every lexeme it begins, as <c>'word':*</c> does.
    /// </summary>
    public bool IsPrefix { get; }

    /// <summary>
    /// Gets the operator, or null for an operand.
    /// </summary>
    public PgTsOperator? Operator { get; }

    /// <summary>
    /// Gets a <see cref="PgTsOperator.Phrase"/> operator's distance, or zero for another item.
    /// </summary>
    public ushort Distance { get; }
}

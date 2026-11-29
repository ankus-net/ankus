namespace Ankus;

/// <summary>
/// Identifies a generated PostgreSQL node representation whose type names its own node tag, as C's <c>T_</c> prefix does:
/// <c>Query</c> has <c>T_Query</c>.
/// </summary>
/// <remarks>
/// C names some structures more than once, each with its own tag: <c>DistinctExpr</c> and <c>NullIfExpr</c> are
/// <c>OpExpr</c>. The generated type carries the tag of its own name, so test or allocate the others by their
/// <c>NodeTag</c> value.
/// </remarks>
public interface IPgNativeTaggedNode : IPgNativeNode
{
    /// <summary>
    /// Gets the node tag that the selected headers give this type's name.
    /// </summary>
    static abstract uint Tag { get; }
}

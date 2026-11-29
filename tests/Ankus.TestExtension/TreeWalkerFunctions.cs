using System.Text;
using Ankus.Postgres;

namespace Ankus.TestExtension;

/// <summary>
/// Walks and mutates PostgreSQL node trees through managed callbacks, with one signature on every major, as pgrx 0.20.1's
/// tree walker tests do.
/// </summary>
public static unsafe partial class TreeWalkerFunctions
{
    [PgNativeCallback(nameof(CountColumns))]
    private static partial tree_walker_callback ColumnCounter { get; }

    [PgNativeCallback(nameof(IncrementConstants))]
    private static partial tree_mutator_callback ConstantIncrementer { get; }

    /// <summary>
    /// Counts the column references in a statement's raw parse tree with <c>raw_expression_tree_walker</c>.
    /// </summary>
    /// <param name="sql">The statement to parse.</param>
    /// <returns>The number of ColumnRef nodes.</returns>
    [PgFunction]
    public static int CountColumnReferences(string sql)
    {
        byte[] text = Encoding.UTF8.GetBytes(sql + "\0");
        int count = 0;
        fixed (byte* query = text)
        {
            List* parsed = NativeMethods.pg_parse_query((sbyte*)query);
            // The walker starts below each RawStmt, as PostgreSQL's own callers do.
            for (int index = 0; index < parsed->length; index++)
            {
                var statement = (RawStmt*)parsed->elements[index].ptr_value;
                _ = NativeMethods.raw_expression_tree_walker(statement->stmt, ColumnCounter, &count);
            }
        }

        return count;
    }

    /// <summary>
    /// Adds one to an integer constant in a list with <c>expression_tree_mutator</c>, which copies the tree it walks.
    /// </summary>
    /// <param name="value">The constant's value.</param>
    /// <returns>The mutated value, and whether the mutator returned a new node.</returns>
    [PgFunction]
    public static string IncrementConstant(int value)
    {
        Const* original = NativeMethods.makeConst((uint)PgBuiltInOid.Int4Oid, -1, 0, 4, unchecked((ulong)value), false, true);
        // A mutator rewrites a node's children, so the constant goes in a list, whose elements are its children.
        List* list = NativeMethods.lappend(null, original);
        var copy = (List*)NativeMethods.expression_tree_mutator((Node*)list, ConstantIncrementer, null);
        var mutated = (Const*)copy->elements[0].ptr_value;
        return $"{unchecked((int)mutated->constvalue)}|{mutated != original}";
    }

    private static bool CountColumns(Node* node, void* context)
    {
        if (node == null)
        {
            return false;
        }

        if (PgNodes.DangerousIsA(node, (uint)NodeTag.T_ColumnRef))
        {
            (*(int*)context)++;
        }

        return NativeMethods.raw_expression_tree_walker(node, ColumnCounter, context);
    }

    private static Node* IncrementConstants(Node* node, void* context)
    {
        if (PgNodes.DangerousIsA(node, (uint)NodeTag.T_Const))
        {
            var constant = (Const*)node;
            return (Node*)NativeMethods.makeConst(constant->consttype, constant->consttypmod, constant->constcollid,
                constant->constlen, unchecked((ulong)((int)constant->constvalue + 1)), constant->constisnull, constant->constbyval);
        }

        return NativeMethods.expression_tree_mutator(node, ConstantIncrementer, context);
    }
}

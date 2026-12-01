#if !ANKUS_PG13 && !ANKUS_PG14
using Ankus.Postgres;

namespace Ankus.TestExtension;

/// <summary>
/// Calls PostgreSQL's function-like macros through the functions Ankus generates for them, as pgrx's C macro guide
/// calls its generated macros.
/// </summary>
public static class CMacroFunctions
{
    /// <summary>
    /// Evaluates scalar macros: an alignment, composed ACL macros, an arithmetic macro with a signed and an unsigned
    /// overload, a comparison with a negative C value, and an assignment through a transaction ID's address.
    /// </summary>
    /// <returns>Each result, separated by bars.</returns>
    [PgFunction]
    public static unsafe string ScalarMacros()
    {
        ulong aligned = NativeMethods.BUFFERALIGN(33);
        ulong privileges = NativeMethods.ACL_OPTION_TO_PRIVS(NativeMethods.ACL_GRANT_OPTION_FOR(1));
        long capacity = NativeMethods.PGLZ_MAX_OUTPUT(1024L);
        ulong unsignedMinimum = NativeMethods.Min(8192UL, 3UL);
        long minimum = NativeMethods.Min(8192L, -1L);
        uint xid = uint.MaxValue;
        // TransactionIdAdvance assigns to its operand, so the function takes its address and skips the special IDs.
        NativeMethods.TransactionIdAdvance(&xid);
        return $"{aligned}|{NativeMethods.ACL_GRANT_OPTION_FOR(1)}|{privileges}|{capacity}|{unsignedMinimum}|{minimum}|{xid}";
    }

    /// <summary>
    /// Allocates, tags, tests and casts nodes through macros that take a node type, and allocates a plain object.
    /// </summary>
    /// <returns>Each result, separated by bars.</returns>
    [PgFunction]
    public static unsafe string NodeTypeMacros()
    {
        Query* query = NativeMethods.makeNode<Query>();
        bool zeroed = query->commandType == 0 && query->rtable == null;
        bool isQuery = NativeMethods.IsA<Query>(query);
        bool isReference = NativeMethods.IsA<RangeTblRef>(query);
        bool cast = NativeMethods.castNode<Query>(query) == query;
        Node node = default;
        _ = NativeMethods.NodeSetTag(&node, NodeTag.T_RangeTblRef);
        long* value = NativeMethods.palloc_object<long>();
        *value = -7;
        return $"{NativeMethods.nodeTag(query) == NodeTag.T_Query}|{zeroed}|{isQuery}|{isReference}|{cast}|" +
            $"{NativeMethods.nodeTag(&node) == NodeTag.T_RangeTblRef}|{*value}";
    }

    /// <summary>
    /// Reads backend state through an object-like macro, checks for interrupts, returns a Datum through a return macro,
    /// and reads a name's characters in place.
    /// </summary>
    /// <returns>Each result, separated by bars.</returns>
    [PgFunction]
    public static unsafe string BackendMacros()
    {
        NativeMethods.CHECK_FOR_INTERRUPTS();
        nameData name = default;
        name.data[0] = (sbyte)'p';
        name.data[1] = (sbyte)'g';
        // NameStr points into the caller's NameData, so it reads the characters in place.
        sbyte* characters = NativeMethods.NameStr(&name);
        return $"{NativeMethods.InHotStandby()}|{NativeMethods.PG_RETURN_DATUM(42)}|{characters == (sbyte*)&name}|" +
            $"{new string(characters)}";
    }

    /// <summary>
    /// Reads members and arrays through the macros pgrx takes a member name or an array for: a string option at the offset
    /// its member holds, a list cursor advanced to a cell and past the end, and the length of a name's character array.
    /// </summary>
    /// <returns>Each result, separated by bars.</returns>
    [PgFunction]
    public static unsafe string MemberMacros()
    {
        // A string option's member holds the string's offset from the options themselves, or zero when it is unset.
        byte* options = stackalloc byte[16];
        *(int*)(options + 4) = 8;
        options[8] = (byte)'o';
        options[9] = (byte)'k';
        options[10] = 0;
        sbyte* text = NativeMethods.GET_STRING_RELOPTION(options, (int*)(options + 4));
        bool inside = (byte*)text == options + 8;
        string option = new(text);
        *(int*)(options + 4) = 0;
        bool unset = NativeMethods.GET_STRING_RELOPTION(options, (int*)(options + 4)) == null;

        List* list = NativeMethods.lappend_int(NativeMethods.lappend_int(null, 10), 20);
        ListCell* cell = null;
        int index = 1;
        ListCell* second = NativeMethods.multi_for_advance_cell(&cell, &list, &index);
        bool assigned = cell == second;
        index = 2;
        bool past = NativeMethods.multi_for_advance_cell(&cell, &list, &index) == null && cell == null;
        nameData name = default;
        return $"{option}|{inside}|{unset}|{NativeMethods.lfirst_int(second)}|{assigned}|{past}|{Length(name.data)}";
    }

    // The type of a name's character array differs between majors, so the field's own type is the type argument.
    private static ulong Length<TArray>(TArray array) where TArray : unmanaged
    {
        _ = array;
        unsafe
        {
            return NativeMethods.lengthof<TArray, sbyte>();
        }
    }
}
#endif

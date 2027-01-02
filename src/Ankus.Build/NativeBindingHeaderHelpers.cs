using System.Collections.Concurrent;
using System.Text;

namespace Ankus.Build;

/// <summary>
/// Supplies addressable selected-header contracts for native helpers absent from a major's pgrx foreign inventory.
/// </summary>
internal static class NativeBindingHeaderHelpers
{
    /// <summary>
    /// Begins the name of each wrapper Ankus defines for a function-like macro.
    /// </summary>
    internal const string WrapperPrefix = "ankus_header_";

    /// <summary>
    /// Gets native storage used by helpers whose public prototypes expose only an untyped page address, and the client
    /// connection <c>Port</c> that pgrx declares by hand.
    /// </summary>
    internal static IReadOnlyList<string> RequiredTypes { get; } = Array.AsReadOnly<string>(["PageHeaderData", "Port"]);

    /// <summary>
    /// Gets the globals that pgrx declares by hand in its <c>libpq</c> module, outside its generated bindings.
    /// </summary>
    internal static IReadOnlyList<string> RequiredGlobals { get; } = Array.AsReadOnly<string>(["ClientAuthentication_hook"]);

    /// <summary>
    /// Includes the client authentication declarations that pgrx's generated bindings leave out, so the selected headers
    /// lay out <c>Port</c>.
    /// </summary>
    /// <remarks>
    /// A server built with GSSAPI includes its headers from <c>libpq/libpq-be.h</c>. <c>Port</c> refers to GSSAPI state
    /// only through a pointer, so when those headers are missing the declarations compile as for a server without
    /// GSSAPI and <c>Port</c> keeps its layout. A server built with OpenSSL needs the OpenSSL headers, because
    /// PostgreSQL 13 through 17 declare <c>Port</c>'s OpenSSL fields only with them.
    /// </remarks>
    internal const string AuthenticationSource = """

        #if defined(ENABLE_GSS) && defined(__has_include)
        #if defined(HAVE_GSSAPI_H)
        #if !__has_include(<gssapi.h>) || (PG_VERSION_NUM >= 180000 && !__has_include(<gssapi_ext.h>))
        #define ANKUS_HEADER_WITHOUT_GSS
        #endif
        #elif !__has_include(<gssapi/gssapi.h>) || (PG_VERSION_NUM >= 180000 && !__has_include(<gssapi/gssapi_ext.h>))
        #define ANKUS_HEADER_WITHOUT_GSS
        #endif
        #endif
        #ifdef ANKUS_HEADER_WITHOUT_GSS
        #undef ENABLE_GSS
        #endif
        #include "libpq/auth.h"
        #ifdef ANKUS_HEADER_WITHOUT_GSS
        #define ENABLE_GSS 1
        #undef ANKUS_HEADER_WITHOUT_GSS
        #endif

        """;

    private static readonly ConcurrentDictionary<int, IReadOnlyList<NativeMacroWrapper>> s_macros = new();
    private static readonly ConcurrentDictionary<string, NativeMacroWrapper> s_wrappers = new(StringComparer.Ordinal);

    /// <summary>
    /// Adds the C functions typed for the selected headers' function-like macros to a major's helpers, as pgrx 0.20
    /// generates its macros from the headers it builds against.
    /// </summary>
    /// <param name="major">The selected PostgreSQL major.</param>
    /// <param name="macros">The wrappers, or null for none.</param>
    internal static void Register(int major, IReadOnlyList<NativeMacroWrapper>? macros)
    {
        s_macros[major] = macros ?? [];
        foreach (NativeMacroWrapper macro in macros ?? [])
        {
            s_wrappers[WrapperPrefix + macro.Name] = macro;
        }
    }

    /// <summary>
    /// Names the C# method that calls a native function: a macro's own name for each of its overloads.
    /// </summary>
    /// <param name="name">The function's symbol.</param>
    /// <param name="nativeName">Its native name.</param>
    /// <returns>The method name.</returns>
    internal static string MethodName(string name, string nativeName)
        => s_wrappers.TryGetValue(nativeName, out NativeMacroWrapper? macro) ? macro.Macro : name;

    /// <summary>
    /// Lists a wrapped macro's type operands, which C# passes as type arguments.
    /// </summary>
    /// <param name="nativeName">The function's native name.</param>
    /// <returns>The type operands, or none.</returns>
    internal static IReadOnlyList<NativeMacroTypeOperand> TypeOperands(string nativeName)
        => s_wrappers.TryGetValue(nativeName, out NativeMacroWrapper? macro) ? macro.Types : [];

    /// <summary>
    /// Describes what a native function runs, naming a wrapped macro and its header.
    /// </summary>
    /// <param name="nativeName">The function's native name.</param>
    /// <returns>The description.</returns>
    internal static string Describe(string nativeName)
        => s_wrappers.TryGetValue(nativeName, out NativeMacroWrapper? macro) ? $"PostgreSQL's {macro.Macro} macro from {macro.File}"
            : nativeName.StartsWith(WrapperPrefix, StringComparison.Ordinal) ? $"PostgreSQL's {nativeName[WrapperPrefix.Length..]} helper"
            : nativeName;

    /// <summary>
    /// Lists the supported major's native helpers without replacing existing foreign declarations.
    /// </summary>
    /// <param name="major">The selected PostgreSQL major.</param>
    /// <returns>Native declarations and explicit macro wrappers whose types are measured by the compiler.</returns>
    internal static IReadOnlyList<NativeBindingHeaderHelper> Read(int major)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(major, 13);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(major, 19);
        var helpers = new List<NativeBindingHeaderHelper>
        {
            Direct("pg_add_s32_overflow"),
            Macro("GETSTRUCT", "char *", "HeapTuple value", "return GETSTRUCT(value);"),
            Macro("TYPEALIGN", "uintptr_t", "uintptr_t alignment, uintptr_t value", "return TYPEALIGN(alignment, value);"),
            Macro("MAXALIGN", "uintptr_t", "uintptr_t value", "return MAXALIGN(value);"),
            Direct("GetMemoryChunkContext"),
            Macro("MemoryContextIsValid", "bool", "MemoryContext value", "return MemoryContextIsValid(value);"),
            Direct("MemoryContextSwitchTo"),
            Macro("TransactionIdIsNormal", "bool", "TransactionId value", "return TransactionIdIsNormal(value);"),
            Direct("TransactionIdPrecedes"),
            Direct("TransactionIdPrecedesOrEquals"),
            Direct("TransactionIdFollows"),
            Direct("TransactionIdFollowsOrEquals"),
            Macro("type_is_array", "bool", "Oid value", "return type_is_array(value);"),
            Macro("BufferIsLocal", "bool", "Buffer value", "return BufferIsLocal(value);"),
            major < 16
                ? Macro("BufferIsValid", "bool", "Buffer value", "return BufferIsValid(value);")
                : Direct("BufferIsValid"),
            Macro("ItemIdGetOffset", "unsigned int", "const ItemIdData *value", "return ItemIdGetOffset(value);"),
            // PostgreSQL removed these simple macros in newer majors; pgrx retains their predicates.
            Macro("PageIsValid", "bool", major < 18 ? "Page value" : "const PageData *value", "return value != NULL;"),
            Macro("PageSizeIsValid", "bool", "Size value", "return value == BLCKSZ;"),
            Macro("SizeOfPageHeaderData", "Size", "void", "return SizeOfPageHeaderData;"),
            // PortalRun's count for every row, LONG_MAX, with the platform's C long width.
            Macro("FETCH_ALL", "long", "void", "return FETCH_ALL;"),
            Direct("PageValidateSpecialPointer"),
            Macro("HeapTupleHeaderGetNatts", "uint16", "const HeapTupleHeaderData *value", "return HeapTupleHeaderGetNatts(value);"),
            major < 15
                ? Macro("heap_getattr", "Datum", "HeapTuple value, int attribute, TupleDesc descriptor, bool *is_null", "return heap_getattr(value, attribute, descriptor, is_null);")
                : Direct("heap_getattr"),
        };
        // PostgreSQL 16 turned the tree walkers and mutators into macros over *_impl functions with typed callbacks.
        // These wrappers give every major the 16+ signatures under the original names, as pgrx 0.20.1 does, so a
        // managed callback has one typed function pointer to implement on every major.
        helpers.AddRange([
            Macro("expression_tree_walker", "bool", "Node *node, tree_walker_callback walker, void *context",
                "return expression_tree_walker(node, walker, context);"),
            Macro("raw_expression_tree_walker", "bool", "Node *node, tree_walker_callback walker, void *context",
                "return raw_expression_tree_walker(node, walker, context);"),
            Macro("query_tree_walker", "bool", "Query *query, tree_walker_callback walker, void *context, int flags",
                "return query_tree_walker(query, walker, context, flags);"),
            Macro("range_table_walker", "bool", "List *rtable, tree_walker_callback walker, void *context, int flags",
                "return range_table_walker(rtable, walker, context, flags);"),
            Macro("range_table_entry_walker", "bool", "RangeTblEntry *rte, tree_walker_callback walker, void *context, int flags",
                "return range_table_entry_walker(rte, walker, context, flags);"),
            Macro("query_or_expression_tree_walker", "bool", "Node *node, tree_walker_callback walker, void *context, int flags",
                "return query_or_expression_tree_walker(node, walker, context, flags);"),
            Macro("planstate_tree_walker", "bool", "struct PlanState *planstate, planstate_tree_walker_callback walker, void *context",
                "return planstate_tree_walker(planstate, walker, context);"),
            Macro("expression_tree_mutator", "Node *", "Node *node, tree_mutator_callback mutator, void *context",
                "return expression_tree_mutator(node, mutator, context);"),
            Macro("query_tree_mutator", "Query *", "Query *query, tree_mutator_callback mutator, void *context, int flags",
                "return query_tree_mutator(query, mutator, context, flags);"),
            Macro("range_table_mutator", "List *", "List *rtable, tree_mutator_callback mutator, void *context, int flags",
                "return range_table_mutator(rtable, mutator, context, flags);"),
            Macro("query_or_expression_tree_mutator", "Node *", "Node *node, tree_mutator_callback mutator, void *context, int flags",
                "return query_or_expression_tree_mutator(node, mutator, context, flags);"),
        ]);
        if (major < 19)
        {
            helpers.AddRange([
                Macro("SpinLockInit", "void", "volatile slock_t *value", "SpinLockInit(value);"),
                Macro("SpinLockAcquire", "void", "volatile slock_t *value", "SpinLockAcquire(value);"),
                Macro("SpinLockRelease", "void", "volatile slock_t *value", "SpinLockRelease(value);"),
                Macro("SpinLockFree", "bool", "slock_t *value", "return SpinLockFree(value);"),
            ]);
        }
        else
        {
            helpers.AddRange([Direct("SpinLockInit"), Direct("SpinLockAcquire"), Direct("SpinLockRelease")]);
        }

        helpers.AddRange(major < 16 ?
        [
            Macro("BufferGetBlock", "Block", "Buffer value", "return BufferGetBlock(value);"),
            Macro("BufferGetPage", "Page", "Buffer value", "return BufferGetPage(value);"),
            // The macro only reads its argument inside AssertMacro, which disappears in release servers.
            Macro("BufferGetPageSize", "Size", "Buffer value", "(void)value; return BufferGetPageSize(value);"),
            Macro("PageIsEmpty", "bool", "Page value", "return PageIsEmpty(value);"),
            Macro("PageIsNew", "bool", "Page value", "return PageIsNew(value);"),
            Macro("PageGetItemId", "ItemId", "Page value, OffsetNumber offset", "return PageGetItemId(value, offset);"),
            Macro("PageGetContents", "char *", "Page value", "return PageGetContents(value);"),
            Macro("PageGetPageSize", "Size", "Page value", "return PageGetPageSize(value);"),
            Macro("PageGetPageLayoutVersion", "uint8", "Page value", "return PageGetPageLayoutVersion(value);"),
            Macro("PageSetPageSizeAndVersion", "void", "Page value, Size size, uint8 version", "PageSetPageSizeAndVersion(value, size, version);"),
            Macro("PageGetSpecialSize", "uint16", "Page value", "return PageGetSpecialSize(value);"),
            Macro("PageGetItem", "Item", "Page value, ItemId item", "return PageGetItem(value, item);"),
            Macro("PageGetMaxOffsetNumber", "OffsetNumber", "Page value", "return PageGetMaxOffsetNumber(value);"),
        ] :
        [
            Direct("BufferGetBlock"), Direct("BufferGetPage"), Direct("BufferGetPageSize"),
            Direct("PageIsEmpty"), Direct("PageIsNew"), Direct("PageGetItemId"), Direct("PageGetContents"),
            Direct("PageGetPageSize"), Direct("PageGetPageLayoutVersion"), Direct("PageSetPageSizeAndVersion"),
            Direct("PageGetSpecialSize"), Direct("PageGetItem"), Direct("PageGetMaxOffsetNumber"),
        ]);
        helpers.Add(major is 16 or 17 ? Direct("PageGetSpecialPointer")
            : Macro("PageGetSpecialPointer", "char *", "Page value", "return PageGetSpecialPointer(value);"));
        helpers.AddRange(major < 18 ?
        [
            Macro("HeapTupleHeaderIsHeapOnly", "bool", "const HeapTupleHeaderData *value", "return HeapTupleHeaderIsHeapOnly(value);"),
            Macro("HeapTupleHeaderIsHotUpdated", "bool", "const HeapTupleHeaderData *value", "return HeapTupleHeaderIsHotUpdated(value);"),
            Macro("HeapTupleHeaderXminInvalid", "bool", "const HeapTupleHeaderData *value", "return HeapTupleHeaderXminInvalid(value);"),
            Macro("HeapTupleHeaderXminFrozen", "bool", "const HeapTupleHeaderData *value", "return HeapTupleHeaderXminFrozen(value);"),
            Macro("HeapTupleHeaderGetRawCommandId", "CommandId", "const HeapTupleHeaderData *value", "return HeapTupleHeaderGetRawCommandId(value);"),
            Macro("HeapTupleHeaderGetRawXmin", "TransactionId", "const HeapTupleHeaderData *value", "return HeapTupleHeaderGetRawXmin(value);"),
            Macro("HeapTupleHeaderGetXmin", "TransactionId", "const HeapTupleHeaderData *value", "return HeapTupleHeaderGetXmin(value);"),
            Macro("HeapTupleNoNulls", "bool", "const HeapTupleData *value", "return HeapTupleNoNulls(value);"),
        ] :
        [
            Direct("HeapTupleHeaderIsHeapOnly"), Direct("HeapTupleHeaderIsHotUpdated"), Direct("HeapTupleHeaderXminInvalid"),
            Direct("HeapTupleHeaderXminFrozen"), Direct("HeapTupleHeaderGetRawCommandId"), Direct("HeapTupleHeaderGetRawXmin"),
            Direct("HeapTupleHeaderGetXmin"), Direct("HeapTupleNoNulls"),
        ]);
        helpers.AddRange(NativeBindingHeaderTransitions.Read(major).Select(static transition =>
            Macro(transition.Name, transition.Result, transition.Parameters, NativeBindingHeaderTransitions.Body(transition))));
        if (s_macros.TryGetValue(major, out IReadOnlyList<NativeMacroWrapper>? macros))
        {
            HashSet<string> names = [.. helpers.Select(static helper => helper.Name)];
            helpers.AddRange(macros.Where(macro => !names.Contains(macro.Name))
                .Select(static macro => Macro(macro.Name, macro.Result, macro.Parameters, macro.Body)));
        }

        return helpers.AsReadOnly();
    }

    /// <summary>
    /// Selects missing helper requests and the hand-declared globals while keeping generated foreign declarations
    /// authoritative.
    /// </summary>
    /// <param name="inventory">The pinned generated foreign inventory.</param>
    /// <returns>Required supplemental native functions and globals, ordered by their public names.</returns>
    internal static IReadOnlyList<NativeHeaderRequest> Requests(NativeBindingRawCatalog inventory)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        var requests = new List<NativeHeaderRequest>();
        foreach (NativeBindingHeaderHelper helper in Read(inventory.PostgresMajor))
        {
            if (inventory.Globals.ContainsKey(helper.Name))
            {
                throw new FormatException($"Native helper '{helper.Name}' conflicts with a global declaration.");
            }

            if (!inventory.Functions.ContainsKey(helper.Name))
            {
                requests.Add(new(helper.Name, helper.NativeName, true));
            }
        }

        foreach (string global in RequiredGlobals)
        {
            if (inventory.Functions.ContainsKey(global))
            {
                throw new FormatException($"Native global '{global}' conflicts with a function declaration.");
            }

            if (!inventory.Globals.ContainsKey(global))
            {
                requests.Add(new(global, global, false));
            }
        }

        return Array.AsReadOnly(requests.OrderBy(static value => value.Name, StringComparer.Ordinal).ToArray());
    }

    /// <summary>
    /// Makes each macro addressable before every compiler observation and actual native body compilation.
    /// </summary>
    /// <param name="major">The selected PostgreSQL major.</param>
    /// <returns>Internal C wrappers compiled against that major's original headers.</returns>
    internal static string Source(int major)
    {
        var source = new StringBuilder("\n#ifndef ANKUS_NATIVE_HEADER_HELPERS\n#define ANKUS_NATIVE_HEADER_HELPERS\n");
        if (major < 16)
        {
            // The callback types PostgreSQL 16 declares, which the walker and mutator wrappers take on every major.
            source.Append("typedef bool (*tree_walker_callback) (Node *node, void *context);\n")
                .Append("typedef bool (*planstate_tree_walker_callback) (struct PlanState *planstate, void *context);\n")
                .Append("typedef Node *(*tree_mutator_callback) (Node *node, void *context);\n");
        }

        foreach (NativeBindingHeaderHelper helper in Read(major))
        {
            source.Append(helper.Source);
        }

        source.AppendLine("#endif");
        return source.ToString();
    }

    /// <summary>
    /// Enables only macro implementations that the current native translation unit needs.
    /// </summary>
    /// <param name="major">The selected PostgreSQL major.</param>
    /// <param name="symbols">The native functions being compiled or verified.</param>
    /// <returns>Preprocessor selections placed before the selected headers.</returns>
    internal static string Definitions(int major, IEnumerable<NativeHeaderSymbol> symbols)
        => WrapperDefinitions(major, symbols.Where(static symbol => symbol.IsFunction).Select(static symbol => symbol.NativeName));

    /// <summary>
    /// Selects the macro wrapper definitions for the named native functions.
    /// </summary>
    /// <param name="major">The selected PostgreSQL major.</param>
    /// <param name="functions">The native names of the selected functions.</param>
    /// <returns>Definitions that make each selected wrapper's body part of the translation unit.</returns>
    internal static string WrapperDefinitions(int major, IEnumerable<string> functions)
    {
        HashSet<string> selected = [.. functions];
        var source = new StringBuilder();
        foreach (NativeBindingHeaderHelper helper in Read(major).Where(helper => helper.Source is not null && selected.Contains(helper.NativeName)))
        {
            source.Append("#define ANKUS_DEFINE_HEADER_").Append(helper.Name).AppendLine();
        }

        return source.ToString();
    }

    private static NativeBindingHeaderHelper Direct(string name) => new(name, name, null);

    private static NativeBindingHeaderHelper Macro(string name, string result, string parameters, string body)
    {
        string native = WrapperPrefix + name;
        return new(name, native, $"extern {result} {native}({parameters});\n" +
            $"#if defined(ANKUS_DEFINE_HEADER_{name})\n" +
            "#if !defined(_WIN32)\n__attribute__((visibility(\"hidden\")))\n#endif\n" +
            $"{result} {native}({parameters})\n{{\n    {body}\n}}\n#endif\n");
    }
}

/// <summary>
/// Retains a helper's public name, addressable native declaration and optional macro implementation.
/// </summary>
/// <param name="Name">The public PostgreSQL helper name.</param>
/// <param name="NativeName">The native function or internal wrapper measured by Clang.</param>
/// <param name="Source">An internal wrapper, or null when the selected headers provide the declaration.</param>
internal sealed record NativeBindingHeaderHelper(string Name, string NativeName, string? Source);

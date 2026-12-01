namespace Ankus.Build.Tests;

/// <summary>
/// Checks how function-like macros become C functions, as pgrx 0.20 generates a macro for each one it can type: the
/// preprocessor's definitions and expansions, and the compiler-checked typing of each operand and result.
/// </summary>
[TestClass]
public sealed class NativeBindingMacroFunctionsTests(TestContext context)
{
    private const string Header = """
        #include <stdbool.h>
        #include <stddef.h>
        #include <stdint.h>
        #include <stdlib.h>
        #include <string.h>

        /* PostgreSQL's c.h supplies these to every header. */
        typedef int64_t int64;
        typedef uint64_t uint64;
        typedef int16_t int16;
        typedef uint16_t uint16;
        typedef int32_t int32;
        typedef uint32_t uint32;
        typedef unsigned int TransactionId;
        typedef unsigned long Datum;
        typedef enum NodeTag { T_Invalid, T_Holder } NodeTag;
        typedef struct Node { NodeTag type; } Node;
        typedef struct Inner { TransactionId xid; } Inner;
        typedef struct Holder { NodeTag type; int count; Inner inner; } Holder;
        typedef struct NullableArg { Datum value; int isnull; } NullableArg;
        typedef struct CallInfo { short nargs; NullableArg args[8]; } CallInfo;
        typedef struct Link { int next; } Link;
        typedef struct Proc { int id; Link link; } Proc;
        typedef struct Options { int vl_len_; int path; } Options;
        typedef struct Cell { int value; } Cell;
        typedef struct Cells { int length; Cell *elements; } Cells;
        typedef struct Cursor { const Cells *l; int i; } Cursor;
        extern int Ready;
        extern void Touch(TransactionId xid);
        extern void Note(const char *file, int line);
        extern void PushOffset(int procno, size_t offset);

        #define FirstNormal ((TransactionId) 3)
        #define IsNormal(xid) ((xid) >= FirstNormal)
        #define InnerXid(h) ((h)->inner.xid)
        #define ArgValue(n) (fcinfo->args[n].value)
        #define Bigger(a, b) ((a) > (b) ? (a) : (b))
        #define Advance(x) do { (x)++; } while (0)
        #define ReturnValue(v) return (v)
        #define TouchIt(x) Touch(x)
        #define IsReady (Ready != 0)
        #define IsNode(ptr, _type_) (((const Node *) (ptr))->type == T_##_type_)
        #define NewObject(type) ((type *) malloc(sizeof(type)))
        #define PushLink(procno, member) PushOffset((procno), offsetof(Proc, member))
        #define ReadMember(p, member) ((p)->member)
        #define FirstIsBang(x) (*(x) == '!')
        #define CopyInto(dst, src) memcpy(&(dst), (src), sizeof(dst))
        #define CopyNoted(dst, src) do { Note(__FILE__, __LINE__); memcpy(&(dst), (src), sizeof(dst)); } while (0)
        #define IsAlignedTo(p, type) (((uintptr_t) (p) % sizeof(type)) == 0)
        #define CountOf(a) (sizeof(a) / sizeof((a)[0]))
        #define SizeAndSecond(a) (sizeof(a) + (a)[1])
        #define MemberAndValue(p, m) ((p)->m + (m))
        #define FirstAs(type, p) (*(type *) (p) + (type) 0)
        #define GetStringOption(optstruct, member) ((optstruct)->member == 0 ? NULL : (char *) (optstruct) + (optstruct)->member)
        #define AdvanceCell(cell, state, l, i) (cell = (state.l != NULL && state.i < state.l->length) ? &state.l->elements[state.i] : NULL)
        #ifdef USE_ASSERT_CHECKING
        #define CheckXid(x) Touch(x)
        #else
        #define CheckXid(x) ((void) 0)
        #endif
        #define Pasted(x) x##_suffix
        #define Loop(i) for ((i) = 0; (i) < 3; (i)++)
        #define OpenBlock() {
        """;

    /// <summary>
    /// The definition dump names each macro's header through its line markers; a later definition replaces an earlier one,
    /// an undefinition removes it, and a macro outside the include root is left out.
    /// </summary>
    [TestMethod]
    public void DefinitionsKeepTheFinalDefinitionUnderTheRoot()
    {
        string[] lines =
        [
            "# 1 \"/pg/include/server/fmgr.h\" 1",
            "#define PG_NARGS() (fcinfo->nargs)",
            "#define OLD(x) x",
            "#define Plain 3",
            "# 1 \"/usr/include/stdlib.h\" 1",
            "#define EXIT_FAILURE 1",
            "# 12 \"/pg/include/server/fmgr.h\" 2",
            "#undef OLD",
            "#define PG_NARGS() (fcinfo->nargs + 0)",
        ];
        Dictionary<string, (string File, IReadOnlyList<string>? Formals)> macros = NativeBindingMacroExpansions.Definitions(lines, "/pg/include/server/");
        Assert.HasCount(2, macros);
        Assert.AreEqual("fmgr.h", macros["PG_NARGS"].File);
        Assert.IsEmpty(macros["PG_NARGS"].Formals!);
        Assert.IsNull(macros["Plain"].Formals);
        Assert.IsFalse(macros.ContainsKey("EXIT_FAILURE"));
    }

    /// <summary>
    /// The lexer keeps multi-character punctuators, literals with prefixes and exponents, and keywords apart from names.
    /// </summary>
    [TestMethod]
    public void TokenizeSplitsPreprocessedC()
    {
        string[] tokens = [.. NativeBindingMacroExpansions.Tokenize("((x)->a.b <<= 1.5e+3) && L\"s\\\"\" 'c' ... sizeof(int)")
            .Select(static token => token.Text)];
        Assert.AreSequenceEqual(
            ["(", "(", "x", ")", "->", "a", ".", "b", "<<=", "1.5e+3", ")", "&&", "L\"s\\\"\"", "'c'", "...", "sizeof", "(", "int", ")"], tokens);
        Assert.AreEqual(NativeCTokenKind.Keyword, NativeBindingMacroExpansions.Tokenize("sizeof")[0].Kind);
        Assert.AreEqual(NativeCTokenKind.Identifier, NativeBindingMacroExpansions.Tokenize("fcinfo")[0].Kind);
    }

    /// <summary>
    /// A declarator goes after a pointer's star and inside a function pointer's parentheses.
    /// </summary>
    [TestMethod]
    public void DeclarePlacesTheName()
    {
        Assert.AreEqual("int value", NativeMacroDiagnostics.Declare("int", "value"));
        Assert.AreEqual("char *value", NativeMacroDiagnostics.Declare("char *", "value"));
        Assert.AreEqual("void (*callback)(int)", NativeMacroDiagnostics.Declare("void (*)(int)", "callback"));
    }

    /// <summary>
    /// The compiler types each operand from its uses, as pgrx's generated macros accept the operands their C uses allow:
    /// a comparison with a typed constant, a member chain through a subscript, a function's parameter, an identifier read
    /// from the caller, an operand assigned to, and a type the caller names. An operand only computed with gets an
    /// overload per family, a return macro returns a Datum, and the macros that need the caller's spelling are skipped.
    /// </summary>
    [TestMethod]
    public async Task MacrosBecomeTypedFunctions()
    {
        string directory = Directory.CreateTempSubdirectory("ankus-macro-functions-").FullName;
        try
        {
            string include = Directory.CreateDirectory(Path.Join(directory, "server")).FullName;
            await File.WriteAllTextAsync(Path.Join(include, "test.h"), Header, context.CancellationToken);
            string compiler = await HostCompilers.ClangAsync();
            string library = await NativeBindingRecordCommand.FindLibraryAsync(compiler,
                await NativeBindingHeaderCatalogCommand.ClangMajorAsync(compiler, context.CancellationToken), context.CancellationToken);
            string[] options = OperatingSystem.IsWindows()
                ? ["/nologo", "/std:c11", "/imsvc", include, "/Zs"]
                : ["-std=gnu11", "-Wall", "-Wextra", "-Werror", "-isystem", include, "-fsyntax-only"];
            NativeHeaderCatalogs catalogs = await NativeBindingHeaderCatalogCommand.BuildAsync(compiler, options, "#include \"test.h\"\n", 18,
                include, library, directory, context.CancellationToken);
            Dictionary<string, NativeMacroWrapper> wrappers = catalogs.MacroWrappers!.ToDictionary(static wrapper => wrapper.Name, StringComparer.Ordinal);
            IReadOnlyDictionary<string, string> skips = catalogs.MacroSkips!;
            Assert.IsNotEmpty(wrappers, string.Join("; ", skips.Select(static skip => skip.Key + ": " + skip.Value)));

            AssertWrapper(wrappers, "IsNormal", "bool", "TransactionId xid");
            AssertWrapper(wrappers, "InnerXid", "TransactionId", "Holder *h");
            // An index is only computed with, so it takes any integer type.
            AssertWrapper(wrappers, "ArgValue__int64", "Datum", "int64 n, CallInfo *fcinfo");
            AssertWrapper(wrappers, "ArgValue__uint64", "Datum", "uint64 n, CallInfo *fcinfo");
            Assert.IsFalse(wrappers.ContainsKey("ArgValue__double"));
            AssertWrapper(wrappers, "TouchIt", "void", "TransactionId x");
            AssertWrapper(wrappers, "IsReady", "bool", "void");
            // Only a member offset or member, a type operand or a measured value runs the expansion in place of the macro.
            string[] expanded = ["PushLink", "IsNode", "NewObject", "CopyInto", "CopyNoted", "IsAlignedTo", "CountOf", "ReadMember",
                "GetStringOption", "AdvanceCell"];
            Assert.AreSequenceEqual(expanded.Order(StringComparer.Ordinal),
                wrappers.Values.Where(static wrapper => !wrapper.Body.Contains(wrapper.Macro, StringComparison.Ordinal)).Select(static wrapper => wrapper.Macro)
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
            Assert.Contains("PushOffset", wrappers["PushLink"].Body);
            AssertWrapper(wrappers, "ReturnValue", "Datum", "Datum v");
            AssertWrapper(wrappers, "Bigger__int64", "int64", "int64 a, int64 b");
            AssertWrapper(wrappers, "Bigger__uint64", "uint64", "uint64 a, uint64 b");
            AssertWrapper(wrappers, "Bigger__double", "double", "double a, double b");
            // An operand passed by address is read at its own width, so a place has an overload per integer width and double.
            foreach (string family in new[] { "char", "uchar", "int16", "uint16", "int32", "uint32", "int64", "uint64", "double" })
            {
                Assert.IsTrue(wrappers.ContainsKey("Advance__" + family), family);
            }

            AssertWrapper(wrappers, "Advance__int32", "void", "int32 *x");
            Assert.IsFalse(wrappers.ContainsKey("Bigger"));
            Assert.IsTrue(wrappers.Values.Where(static wrapper => wrapper.Macro == "Bigger").All(static wrapper => wrapper.File == "test.h"));

            Assert.IsTrue(wrappers.ContainsKey("IsNode"), skips.GetValueOrDefault("IsNode"));
            NativeMacroWrapper isNode = AssertWrapper(wrappers, "IsNode", "bool", "void *ptr, NodeTag ankus_tag__type_, size_t ankus_size__type_");
            Assert.AreEqual(new NativeMacroTypeOperand("_type_", IsNode: true, IsResult: false), isNode.Types.Single());
            NativeMacroWrapper newObject = AssertWrapper(wrappers, "NewObject", "void *", "size_t ankus_size_type");
            Assert.AreEqual(new NativeMacroTypeOperand("type", IsNode: false, IsResult: true), newObject.Types.Single());
            // A wrapper runs the expansion with the caller's size and tag, since MSVC compiles wrappers on Windows and has no
            // variable-length array to measure; a type operand stays only in pointer casts, as a stand-in type.
            Assert.Contains("== ankus_tag__type_", isNode.Body);
            Assert.Contains("typedef char ankus_type_type;", newObject.Body);
            Assert.Contains("( ankus_type_type * ) malloc ( (ankus_size_type) )", newObject.Body);
            Assert.DoesNotContain(static wrapper => wrapper.Body.Contains("[ankus_size_", StringComparison.Ordinal), wrappers.Values);
            Assert.AreEqual("uses its operand type beyond sizeof, a pointer cast and a node tag", skips["FirstAs"]);

            // A member named in offsetof is the member's byte offset, and a dereferenced operand's pointee is any byte or integer.
            AssertWrapper(wrappers, "PushLink", "void", "int procno, size_t member");
            AssertWrapper(wrappers, "FirstIsBang__char", "bool", "char *x");
            AssertWrapper(wrappers, "FirstIsBang__uchar", "bool", "unsigned char *x");
            AssertWrapper(wrappers, "FirstIsBang__int64", "bool", "int64 *x");
            AssertWrapper(wrappers, "FirstIsBang__int32", "bool", "int32 *x");
            // A member the macro reads through another operand is passed by address, as pgrx's macros take its name; a base
            // the macro reads nothing else from, as AdvanceCell's state, is no operand.
            AssertWrapper(wrappers, "ReadMember__int32", "int32", "int32 *member");
            NativeMacroWrapper option = AssertWrapper(wrappers, "GetStringOption__int32", "char *", "void *optstruct, int32 *member");
            Assert.Contains("(*member) == 0", option.Body);
            Assert.Contains("( char * ) ( optstruct ) + (*member)", option.Body);
            NativeMacroWrapper cell = AssertWrapper(wrappers, "AdvanceCell__int32", "Cell *", "Cell * *cell, Cells * *l, int32 *i");
            Assert.Contains("(*cell) = ( (*l) != ( ( void * ) 0 ) && (*i) < (*l) -> length ) ? & (*l) -> elements [ (*i) ]", cell.Body);
            Assert.IsFalse(wrappers.ContainsKey("AdvanceCell__uint32"), "An unsigned cursor compares with the signed length.");
            Assert.AreEqual("names a member with its operand m and uses it as a value", skips["MemberAndValue"]);
            // A value sizeof measures is the caller's own, of a type the caller names; one only measured is a type, and an array
            // only measured with its element, as lengthof measures it, has an element type of its own.
            NativeMacroWrapper copy = AssertWrapper(wrappers, "CopyInto", "void *", "void *dst, size_t ankus_size_dst, const void *src");
            Assert.AreEqual(new NativeMacroTypeOperand("dst", IsNode: false, IsResult: false) { IsValue = true }, copy.Types.Single());
            // macOS's memcpy is itself a macro, so only the operands are the same everywhere.
            Assert.Contains("( ((ankus_type_dst *)dst) , ( src ) , (ankus_size_dst)", copy.Body);
            // An expansion keeps __FILE__ and __LINE__, which would otherwise name the build's scratch file and change with it.
            Assert.Contains("Note ( __FILE__ , __LINE__ )", wrappers["CopyNoted"].Body);
            NativeMacroWrapper aligned = AssertWrapper(wrappers, "IsAlignedTo", "bool", "uintptr_t p, size_t ankus_size_type");
            Assert.IsFalse(aligned.Types.Single().IsValue);
            NativeMacroWrapper count = AssertWrapper(wrappers, "CountOf", "size_t", "size_t ankus_size_a, size_t ankus_size_a_element");
            Assert.AreSequenceEqual([new NativeMacroTypeOperand("a", IsNode: false, IsResult: false),
                new NativeMacroTypeOperand("a_element", IsNode: false, IsResult: false)], count.Types);
            Assert.Contains("return (( (ankus_size_a) / (ankus_size_a_element) ));", count.Body);
            Assert.AreEqual("subscripts its operand a other than to measure an element", skips["SizeAndSecond"]);

            // This release header ignores CheckXid's operand, which the assert-enabled flavor passes to Touch, so both flavors
            // type it as a TransactionId.
            AssertWrapper(wrappers, "CheckXid", "void", "TransactionId x");
            Assert.AreEqual("pastes an operand into a name", skips["Pasted"]);
            Assert.AreEqual("begins a statement whose body follows the macro", skips["Loop"]);
            Assert.AreEqual("opens or closes a block that another macro pairs with", skips["OpenBlock"]);
            Assert.IsFalse(wrappers.ContainsKey("FirstNormal"));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static NativeMacroWrapper AssertWrapper(Dictionary<string, NativeMacroWrapper> wrappers, string name, string result, string parameters)
    {
        Assert.IsTrue(wrappers.TryGetValue(name, out NativeMacroWrapper? wrapper), name + ": " + string.Join("; ", wrappers.Values.Select(static value => $"{value.Name} {value.Result} ({value.Parameters})")));
        Assert.AreEqual(result, wrapper.Result, name);
        Assert.AreEqual(parameters, wrapper.Parameters, name);
        return wrapper;
    }
}

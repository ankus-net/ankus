using System.Text;

namespace Ankus.Build;

/// <summary>
/// Reads the shape of each PostgreSQL function-like macro from its tokens, as pgrx 0.20's C macro transpiler does before
/// typing it: its formals and the identifiers it reads from its caller, whether it is an expression, a statement or a
/// return, whether its value is a truth value, and the C types its uses of each operand suggest.
/// </summary>
internal sealed class NativeBindingMacroShapes
{
    private static readonly HashSet<string> s_typeKeywords = new(StringComparer.Ordinal)
    {
        "void", "char", "short", "int", "long", "float", "double", "signed", "unsigned", "_Bool", "const", "volatile", "struct",
        "union", "enum", "__int128", "_Complex", "restrict", "__restrict",
    };

    private static readonly HashSet<string> s_assignments = new(StringComparer.Ordinal)
    {
        "=", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "<<=", ">>=",
    };

    private static readonly HashSet<string> s_comparisons = new(StringComparer.Ordinal) { "==", "!=", "<", ">", "<=", ">=" };

    private readonly NativeBindingHeaderAst _ast;
    private readonly HashSet<string> _known = new(StringComparer.Ordinal);
    private readonly HashSet<string> _types = new(StringComparer.Ordinal);
    private readonly Dictionary<string, AstMacro> _macros = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<AstRecord>> _recordsByField = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _recordNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, bool> _truth = new(StringComparer.Ordinal);
    private readonly Dictionary<(bool IsUnion, string Name), AstRecord> _complete = [];
    private readonly List<(string Name, string Candidate)> _certain = [];
    private readonly HashSet<(string Macro, string Parameter)> _uncertain = [];
    private string _macro = string.Empty;
    private readonly HashSet<string> _typePlaceholders = new(StringComparer.Ordinal);
    private bool _unknownCalls;

    private NativeBindingMacroShapes(NativeBindingHeaderAst ast)
    {
        _ast = ast;
        foreach (AstFunction function in ast.Functions)
        {
            _known.Add(function.Name);
        }

        foreach (AstVariable variable in ast.Variables)
        {
            _known.Add(variable.Name);
        }

        foreach (AstEnum enumeration in ast.Enums.Values)
        {
            foreach ((string name, _) in enumeration.Constants)
            {
                _known.Add(name);
            }
        }

        var sameNamed = new HashSet<(bool IsUnion, string Name)>();
        foreach (NativeCTag named in ast.Typedefs.Select(static typedef => typedef.Type is NativeCTag { Kind: NativeCTagKind.Struct or NativeCTagKind.Union } tag &&
            tag.Name == typedef.Name ? tag : null).OfType<NativeCTag>())
        {
            sameNamed.Add((named.Kind == NativeCTagKind.Union, named.Name));
        }

        foreach (AstTypedef typedef in ast.Typedefs)
        {
            _known.Add(typedef.Name);
            _types.Add(typedef.Name);
            if (typedef.Type is NativeCTag tag)
            {
                _recordNames.TryAdd(tag.Declaration, typedef.Name);
            }
        }

        foreach (AstMacro macro in ast.Macros)
        {
            _known.Add(macro.Name);
            _macros[macro.Name] = macro;
        }

        foreach (AstRecord record in ast.Records.Values)
        {
            // A typedef names the record wherever one does, since an anonymous record that a typedef names has no tag to spell.
            // A typedef of the tag's own name, as in typedef struct Node Node, names it whichever declaration of the tag it
            // refers to, which Clang versions relate to the definition differently.
            if (record.Name.Length != 0)
            {
                string tag = (record.IsUnion ? "union " : "struct ") + record.Name;
                if (sameNamed.Contains((record.IsUnion, record.Name)))
                {
                    _recordNames[record.Id] = record.Name;
                }
                else
                {
                    _recordNames.TryAdd(record.Id, tag);
                }
            }

            if (!record.IsComplete)
            {
                continue;
            }

            if (record.Name.Length != 0)
            {
                _complete.TryAdd((record.IsUnion, record.Name), record);
            }

            foreach (AstField field in record.Fields)
            {
                if (!_recordsByField.TryGetValue(field.Name, out List<AstRecord>? records))
                {
                    _recordsByField[field.Name] = records = [];
                }

                records.Add(record);
            }
        }
    }

    /// <summary>
    /// Reads the shape of each function-like macro, and each object-like one that reads a declared variable, from its
    /// expansion.
    /// </summary>
    /// <param name="ast">The header manifest's declarations and macros.</param>
    /// <param name="expansions">The expansions of the macros under the include root.</param>
    /// <param name="excluded">Names that a function, a global, a constant or a helper already binds.</param>
    /// <returns>Each macro's shape, in name order.</returns>
    /// <param name="unknownCalls">Whether a call to a function these declarations lack is left to the probes.</param>
    internal static IReadOnlyList<NativeMacroShape> Read(NativeBindingHeaderAst ast, IReadOnlyList<NativeMacroExpansion> expansions,
        IReadOnlySet<string> excluded, bool unknownCalls = false)
    {
        ArgumentNullException.ThrowIfNull(ast);
        ArgumentNullException.ThrowIfNull(expansions);
        var shapes = new NativeBindingMacroShapes(ast) { _unknownCalls = unknownCalls };
        HashSet<string> variables = [.. ast.Variables.Select(static variable => variable.Name)];
        var result = new List<NativeMacroShape>();
        foreach (NativeMacroExpansion expansion in expansions)
        {
            if (excluded.Contains(expansion.Name))
            {
                continue;
            }

            // pgrx also wraps an object-like macro that reads a declared variable, such as InHotStandby, as a zero-argument call.
            if (expansion.Formals is null && !expansion.Tokens.Any(token => token.Kind == NativeCTokenKind.Identifier && variables.Contains(token.Text)))
            {
                continue;
            }

            result.Add(shapes.Shape(expansion));
        }

        // An operand whose members several records have, such as fcinfo's context, takes the record the same name has where
        // its own header or a single record decides it, as PostgreSQL names an operand alike across headers.
        var prior = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach ((string name, string candidate) in shapes._certain)
        {
            if (!prior.TryGetValue(name, out Dictionary<string, int>? counts))
            {
                prior[name] = counts = new(StringComparer.Ordinal);
            }

            counts[candidate] = counts.GetValueOrDefault(candidate) + 1;
        }

        for (int index = 0; index < result.Count; index++)
        {
            NativeMacroShape shape = result[index];
            if (shape.Skip is not null || !shape.Parameters.Any(parameter => shapes._uncertain.Contains((shape.Name, parameter.Name))))
            {
                continue;
            }

            result[index] = shape with
            {
                Parameters = [.. shape.Parameters.Select(parameter => !shapes._uncertain.Contains((shape.Name, parameter.Name)) ||
                    !prior.TryGetValue(parameter.Name, out Dictionary<string, int>? counts) ? parameter
                    : parameter with { Candidates = [.. parameter.Candidates.OrderByDescending(candidate => counts.GetValueOrDefault(candidate))] })],
            };
        }

        return result;
    }

    private static string Spell(NativeCToken token) => Encoding.UTF8.GetString(token.Raw);

    private NativeMacroShape Shape(NativeMacroExpansion expansion)
    {
        string name = expansion.Name;
        _macro = name;
        string file = expansion.File;
        IReadOnlyList<string> formals = expansion.Formals ?? [];
        string[] body = [.. expansion.Tokens.Select(static token => token.Text)];
        NativeCTokenKind[] kinds = [.. expansion.Tokens.Select(static token => token.Kind)];
        (MemberRewrite? rewrite, string? memberSkip) = Members(body, kinds, formals);
        if (memberSkip is not null)
        {
            return Skipped(name, file, memberSkip);
        }

        HashSet<int> members = rewrite?.Members ?? [];
        if (rewrite is not null)
        {
            (body, kinds, formals) = (rewrite.Body, rewrite.Kinds, rewrite.Formals);
        }

        string[] placeholders = [.. formals.Select(static (_, index) => NativeBindingMacroExpansions.Formal + index.ToString(System.Globalization.CultureInfo.InvariantCulture))];
        var uses = new OperandUses(formals.Count);
        if (ReadOperands(body, kinds, placeholders, formals, uses) is string operandSkip)
        {
            return Skipped(name, file, operandSkip);
        }

        if (!Balanced(body))
        {
            return Skipped(name, file, "opens or closes a block that another macro pairs with");
        }

        NativeMacroKind kind = Kind(body);
        if (kind != NativeMacroKind.Expression && body[0] is "for" or "while" or "if" or "switch" && Closing(body, 1) == body.Length - 1)
        {
            return Skipped(name, file, "begins a statement whose body follows the macro");
        }

        if (kind == NativeMacroKind.Expression && body.Length == 0)
        {
            kind = NativeMacroKind.Statement;
        }

        var captures = new List<string>();
        if (ReadCaptures(body, kinds, captures) is string captureSkip)
        {
            return Skipped(name, file, captureSkip);
        }

        _typePlaceholders.Clear();
        _typePlaceholders.UnionWith(Enumerable.Range(0, formals.Count)
            .Where(index => uses.Operands[index] is NativeMacroOperand.Type or NativeMacroOperand.NodeType).Select(index => placeholders[index]));
        var parameters = new List<NativeMacroParameter>();
        for (int index = 0; index < formals.Count; index++)
        {
            if (Formal(formals[index], placeholders[index], index, body, file, uses) is not NativeMacroParameter parameter)
            {
                return Skipped(name, file, $"subscripts its operand {formals[index]} other than to measure an element");
            }

            if (members.Contains(index))
            {
                if (parameter.Operand != NativeMacroOperand.Value)
                {
                    return Skipped(name, file, $"names a member with its operand {formals[index]} and measures it");
                }

                // The caller passes the member's address, which the wrapper reads and writes through.
                parameter = parameter with { IsPlace = true };
            }

            parameters.Add(parameter);
        }

        // Each array the macro measures an element of has an element type operand after the captures.
        var elements = new Dictionary<int, int>();
        foreach (int index in Enumerable.Range(0, formals.Count).Where(index => uses.ElementMeasures[index] > 0))
        {
            elements[index] = parameters.Count + captures.Count + elements.Count;
        }

        NativeMacroOperand[] operands = [.. parameters.Select(static parameter => parameter.Operand)];
        string? text = null;
        if (uses.Offsets.Count > 0 || members.Count > 0 ||
            operands.Any(static operand => operand is NativeMacroOperand.Type or NativeMacroOperand.NodeType or NativeMacroOperand.Sized))
        {
            (text, int? rewriteSkip) = OperandExpansion(body, kinds, placeholders, operands, uses.Offsets, elements);
            if (rewriteSkip is int formal)
            {
                return Skipped(name, file, $"uses its operand {formals[formal]} beyond sizeof, a pointer cast and a node tag");
            }
        }

        parameters.AddRange(captures.Select(capture => Parameter(capture, capture, body, capture: true, file)));
        parameters.AddRange(elements.OrderBy(static element => element.Value).Select(element =>
            new NativeMacroParameter(formals[element.Key] + "_element", false, false, [], false, NativeMacroOperand.Type)));
        bool truth = kind == NativeMacroKind.Expression && _macros.TryGetValue(name, out AstMacro? macro) && Truth(Original(macro), [name]);
        return new NativeMacroShape(name, file, parameters, kind, truth, null, expansion.Formals is not null)
        {
            Expansion = text,
        };
    }

    /// <summary>
    /// Records how the expansion uses each formal: pasted into T_, as IsA and castNode paste a node type into its tag; cast
    /// to as a pointer, as palloc_object casts to its type; named in offsetof; measured by sizeof; or subscripted.
    /// </summary>
    /// <returns>Why the macro can't be wrapped, or null.</returns>
    private static string? ReadOperands(string[] body, NativeCTokenKind[] kinds, string[] placeholders, IReadOnlyList<string> formals, OperandUses uses)
    {
        for (int position = 0; position < body.Length; position++)
        {
            string token = body[position];
            if (kinds[position] != NativeCTokenKind.Identifier || !token.Contains(NativeBindingMacroExpansions.Formal, StringComparison.Ordinal))
            {
                continue;
            }

            int pasted = Array.IndexOf(placeholders, token.StartsWith("T_", StringComparison.Ordinal) ? token[2..] : string.Empty);
            if (pasted >= 0)
            {
                uses.Operands[pasted] = NativeMacroOperand.NodeType;
                continue;
            }

            int formal = Array.IndexOf(placeholders, token);
            if (formal < 0)
            {
                return "pastes an operand into a name";
            }

            // A member named in offsetof, as proclist_push_head names its link member, is passed as that member's offset.
            if (position >= 4 && body[position - 1] == "," && position + 1 < body.Length && body[position + 1] == ")" &&
                body[position - 3] == "(" && body[position - 4] is "__builtin_offsetof" or "offsetof")
            {
                uses.Operands[formal] = NativeMacroOperand.Offset;
                uses.Offsets.Add((position - 4, position + 1, formal));
                continue;
            }

            if (position > 0 && body[position - 1] is "->" or ".")
            {
                return $"reads the member its operand {formals[formal]} names, which needs the caller's spelling";
            }

            Use(body, position, formal, uses);
        }

        return null;
    }

    // Counts a use of a formal, whether sizeof measures it, as memcpy's length in VARATT_EXTERNAL_GET_POINTER does, whether it
    // is subscripted, and whether a pointer cast names it as a type.
    private static void Use(string[] body, int position, int formal, OperandUses uses)
    {
        int before = position - 1;
        int after = position + 1;
        while (before >= 0 && after < body.Length && body[before] == "(" && body[after] == ")")
        {
            before--;
            after++;
        }

        uses.Uses[formal]++;
        if (before >= 0 && body[before] == "sizeof")
        {
            uses.Measures[formal]++;
        }
        else if (MeasuredElement(body, before, after) is not null)
        {
            // sizeof of the operand's first element, as lengthof divides by.
            uses.Measures[formal]++;
            uses.ElementMeasures[formal]++;
        }

        uses.Subscripted[formal] |= after < body.Length && body[after] == "[";
        int open = position > 0 && body[position - 1] == "const" ? position - 2 : position - 1;
        if (open >= 0 && body[open] == "(" && position + 2 < body.Length && body[position + 1] == "*" && body[position + 2] == ")" &&
            uses.Operands[formal] == NativeMacroOperand.Value)
        {
            uses.Operands[formal] = NativeMacroOperand.Type;
        }
    }

    /// <summary>
    /// Collects the identifiers the expansion reads from its caller, such as fcinfo, leaving out locals, labels, members,
    /// offsetof designators and the declarations the headers make.
    /// </summary>
    /// <returns>Why the macro can't be wrapped, or null.</returns>
    private string? ReadCaptures(string[] body, NativeCTokenKind[] kinds, List<string> captures)
    {
        var locals = new HashSet<string>(StringComparer.Ordinal);
        for (int position = 0; position < body.Length; position++)
        {
            if (kinds[position] != NativeCTokenKind.Identifier)
            {
                continue;
            }

            string identifier = body[position];
            string previous = position > 0 ? body[position - 1] : string.Empty;
            if (identifier.Contains(NativeBindingMacroExpansions.Formal, StringComparison.Ordinal) || previous is "->" or "." or "struct" or "union" or "enum" ||
                _known.Contains(identifier) || identifier.StartsWith("__", StringComparison.Ordinal) || locals.Contains(identifier) ||
                captures.Contains(identifier) || Designator(body, position))
            {
                continue;
            }

            // A declaration names a local: a type name, or a pointer declarator after one, comes before it.
            if (Declared(body, position))
            {
                locals.Add(identifier);
                continue;
            }

            string next = position + 1 < body.Length ? body[position + 1] : string.Empty;
            if (next == "(")
            {
                if (_unknownCalls)
                {
                    continue;
                }

                return $"calls {identifier}, which the headers don't declare";
            }

            // A label.
            if (next == ":" && (position == 0 || previous is ";" or "{" or "}"))
            {
                continue;
            }

            captures.Add(identifier);
        }

        return null;
    }

    /// <summary>
    /// Reads a formal's parameter. An operand the macro only measures, as PointerIsAligned measures its type, is a type; one
    /// it also uses, as VARATT_EXTERNAL_GET_POINTER copies into its operand, is the caller's value of a type the caller names.
    /// </summary>
    /// <returns>The parameter, or null for an operand that is subscripted other than in sizeof.</returns>
    private NativeMacroParameter? Formal(string formal, string placeholder, int index, string[] body, string file, OperandUses uses)
    {
        NativeMacroParameter parameter = uses.Operands[index] == NativeMacroOperand.Value
            ? Parameter(formal, placeholder, body, capture: false, file)
            : new NativeMacroParameter(formal, false, false, [], false, uses.Operands[index]);
        if (uses.Measures[index] == 0 || parameter.Operand != NativeMacroOperand.Value || parameter.Candidates.Count != 0)
        {
            return parameter;
        }

        // An array the macro only measures, as lengthof measures it and its first element, is a type, whose element type is
        // a type operand of its own.
        if (uses.Subscripted[index] && (uses.Measures[index] != uses.Uses[index] || uses.ElementMeasures[index] == 0))
        {
            return null;
        }

        return parameter with
        {
            Operand = uses.Measures[index] == uses.Uses[index] ? NativeMacroOperand.Type : NativeMacroOperand.Sized,
            IsPlace = false,
        };
    }

    /// <summary>
    /// Finds sizeof of an operand's element, as in sizeof((array)[0]), around an operand whose parentheses end before
    /// <paramref name="before"/> and <paramref name="after"/>.
    /// </summary>
    /// <returns>The span from sizeof through its closing parenthesis, or null.</returns>
    private static (int Sizeof, int End)? MeasuredElement(string[] body, int before, int after)
    {
        if (after + 2 >= body.Length || body[after] != "[" || body[after + 2] != "]" || !body[after + 1].All(char.IsAsciiDigit))
        {
            return null;
        }

        int open = before;
        int close = after + 3;
        while (open >= 0 && close < body.Length && body[open] == "(" && body[close] == ")")
        {
            open--;
            close++;
        }

        return open >= 0 && body[open] == "sizeof" && close > after + 3 ? (open, close) : null;
    }

    // The expansion a macro that takes a member's offset runs, with the offset in place of offsetof.
    /// <summary>
    /// Passes a member that the macro reads through another operand by its address, as pgrx's generated macros take the
    /// member's name: the base and its operator leave the expansion, so (optstruct)->member and state.l become the member
    /// formal, which the wrapper takes as a place. A base the macro reads nothing else from, as multi_for_advance_cell's
    /// state, is no longer an operand.
    /// </summary>
    /// <returns>The rewritten expansion, null when no formal names a member, or why the macro can't be wrapped.</returns>
    private static (MemberRewrite? Rewrite, string? Skip) Members(string[] body, NativeCTokenKind[] kinds, IReadOnlyList<string> formals)
    {
        string[] placeholders = [.. formals.Select(static (_, index) => Marker(NativeBindingMacroExpansions.Formal, index))];
        var bases = new Dictionary<int, int>();
        bool[] removed = new bool[body.Length];
        for (int position = 1; position < body.Length; position++)
        {
            int member = Array.IndexOf(placeholders, body[position]);
            if (member < 0 || body[position - 1] is not ("->" or "."))
            {
                continue;
            }

            if (Base(body, kinds, placeholders, position - 2) is not (int start, int formal) || formal == member ||
                (bases.TryGetValue(member, out int known) && known != formal))
            {
                return (null, $"reads the member its operand {formals[member]} names, which needs the caller's spelling");
            }

            bases[member] = formal;
            Array.Fill(removed, true, start, position - start);
        }

        if (bases.Count == 0)
        {
            return (null, null);
        }

        for (int position = 0; position < body.Length; position++)
        {
            int formal = Array.IndexOf(placeholders, body[position]);
            bool named = position > 0 && body[position - 1] is "->" or ".";
            if (!removed[position] && bases.ContainsKey(formal) && !named)
            {
                return (null, $"names a member with its operand {formals[formal]} and uses it as a value");
            }
        }

        if (bases.Values.Where(bases.ContainsKey).Select(static formal => (int?)formal).FirstOrDefault() is int nested)
        {
            return (null, $"reads the member its operand {formals[nested]} names, which needs the caller's spelling");
        }

        List<int> kept = [.. Enumerable.Range(0, body.Length).Where(position => !removed[position])];
        // A base the macro reads nothing else from leaves the operands; the others keep their order.
        HashSet<int> unused = [.. bases.Values.Where(formal => !kept.Any(position =>
            body[position] == placeholders[formal] || body[position] == "T_" + placeholders[formal]))];
        int[] renumbered = new int[formals.Count];
        var remaining = new List<string>();
        for (int formal = 0; formal < formals.Count; formal++)
        {
            renumbered[formal] = unused.Contains(formal) ? -1 : remaining.Count;
            if (!unused.Contains(formal))
            {
                remaining.Add(formals[formal]);
            }
        }

        string Renumber(string token)
        {
            string pasted = token.StartsWith("T_", StringComparison.Ordinal) ? "T_" : string.Empty;
            int formal = Array.IndexOf(placeholders, token[pasted.Length..]);
            return formal < 0 ? token : pasted + Marker(NativeBindingMacroExpansions.Formal, renumbered[formal]);
        }

        return (new MemberRewrite([.. kept.Select(position => Renumber(body[position]))], [.. kept.Select(position => kinds[position])],
            remaining, [.. bases.Keys.Select(member => renumbered[member])]), null);
    }

    /// <summary>
    /// Finds the formal a member access reads through: the formal alone, or in parentheses, which nothing before it calls or
    /// subscripts.
    /// </summary>
    /// <returns>The base's first token and its formal, or null.</returns>
    private static (int Start, int Formal)? Base(string[] body, NativeCTokenKind[] kinds, string[] placeholders, int end)
    {
        if (end < 0)
        {
            return null;
        }

        int start = end;
        if (body[end] == ")")
        {
            int depth = 0;
            start = -1;
            for (int position = end; position >= 0 && start < 0; position--)
            {
                depth += body[position] == ")" ? 1 : body[position] == "(" ? -1 : 0;
                start = depth == 0 ? position : -1;
            }

            if (start < 0)
            {
                return null;
            }
        }

        int inner = start;
        int outer = end;
        while (inner < outer && body[inner] == "(" && body[outer] == ")")
        {
            inner++;
            outer--;
        }

        int formal = inner == outer ? Array.IndexOf(placeholders, body[inner]) : -1;
        bool called = start > 0 && (kinds[start - 1] is NativeCTokenKind.Identifier or NativeCTokenKind.Literal || body[start - 1] is ")" or "]" or "->" or ".");
        return formal < 0 || called ? null : (start, formal);
    }

    /// <summary>
    /// An expansion with each member access through another operand replaced by the member formal.
    /// </summary>
    /// <param name="Body">The expansion's tokens.</param>
    /// <param name="Kinds">Each token's kind.</param>
    /// <param name="Formals">The remaining formals, renumbered in their order.</param>
    /// <param name="Members">The formals that name members, which the caller passes by address.</param>
    private sealed record MemberRewrite(string[] Body, NativeCTokenKind[] Kinds, IReadOnlyList<string> Formals, HashSet<int> Members);

    /// <summary>
    /// Writes the expansion a wrapper runs in place of the macro, as standard C that MSVC also compiles, which has no
    /// variable-length arrays: each offsetof becomes its offset, each sizeof of a type operand or measured value the size
    /// the caller passes, each pasted node tag the tag the caller passes, and each address of a measured value the caller's
    /// pointer. A type operand stays only in pointer casts, where the wrapper names a stand-in type.
    /// </summary>
    /// <returns>The expansion, or the formal it uses in another way.</returns>
    private static (string? Text, int? Skip) OperandExpansion(string[] body, NativeCTokenKind[] kinds, string[] placeholders,
        NativeMacroOperand[] operands, List<(int Start, int End, int Formal)> offsets, Dictionary<int, int> elements)
    {
        var text = new List<string>();
        int position = 0;
        while (position < body.Length)
        {
            if (offsets.FirstOrDefault(offset => offset.Start == position) is { End: > 0 } offset)
            {
                text.Add(Marker(NativeBindingMacroExpansions.Offset, offset.Formal));
                position = offset.End + 1;
                continue;
            }

            string token = body[position];
            int pasted = token.StartsWith("T_", StringComparison.Ordinal) ? Array.IndexOf(placeholders, token[2..]) : -1;
            if (pasted >= 0)
            {
                text.Add(Marker(NativeBindingMacroExpansions.NodeTag, pasted));
                position++;
                continue;
            }

            int formal = Array.IndexOf(placeholders, token);
            if (formal < 0 || operands[formal] is NativeMacroOperand.Value or NativeMacroOperand.Offset)
            {
                text.Add(token);
                position++;
                continue;
            }

            int before = position - 1;
            int after = position + 1;
            while (before >= 0 && after < body.Length && body[before] == "(" && body[after] == ")")
            {
                before--;
                after++;
            }

            if (elements.TryGetValue(formal, out int element) && MeasuredElement(body, before, after) is (int measure, int end))
            {
                // The sizeof and the parentheses before the formal are already in the text.
                text.RemoveRange(text.Count - (position - measure), position - measure);
                text.Add(Marker(NativeBindingMacroExpansions.Measure, element));
                position = end;
                continue;
            }

            bool measured = before >= 0 && body[before] == "sizeof";
            bool addressed = operands[formal] == NativeMacroOperand.Sized && before >= 0 && body[before] == "&" &&
                (before == 0 || (kinds[before - 1] is not (NativeCTokenKind.Identifier or NativeCTokenKind.Literal) && body[before - 1] is not (")" or "]")));
            if (measured || addressed)
            {
                // The sizeof or address operator and the parentheses before the formal are already in the text.
                text.RemoveRange(text.Count - (position - before), position - before);
                text.Add(Marker(measured ? NativeBindingMacroExpansions.Measure : NativeBindingMacroExpansions.Address, formal));
                position = after;
                continue;
            }

            int open = position > 0 && body[position - 1] == "const" ? position - 2 : position - 1;
            if (operands[formal] == NativeMacroOperand.Sized || open < 0 || body[open] != "(" || position + 1 >= body.Length || body[position + 1] != "*")
            {
                return (null, formal);
            }

            text.Add(token);
            position++;
        }

        return (string.Join(' ', text), null);
    }

    private static string Marker(string prefix, int formal) => prefix + formal.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// How an expansion uses each formal.
    /// </summary>
    private sealed class OperandUses(int count)
    {
        internal NativeMacroOperand[] Operands { get; } = new NativeMacroOperand[count];

        internal int[] Uses { get; } = new int[count];

        internal int[] Measures { get; } = new int[count];

        internal bool[] Subscripted { get; } = new bool[count];

        internal int[] ElementMeasures { get; } = new int[count];

        internal List<(int Start, int End, int Formal)> Offsets { get; } = [];
    }

    // The tokens of a macro's own definition, after its name and formals.
    private static string[] Original(AstMacro macro)
    {
        string[] spelled = [.. macro.Tokens.Select(Spell)];
        if (!macro.IsFunctionLike)
        {
            return spelled[1..];
        }

        int close = Array.IndexOf(spelled, ")");
        return close > 0 ? spelled[(close + 1)..] : [];
    }

    // Whether a name follows a type name, or a pointer declarator after one, as a local's declaration does.
    private bool Declared(string[] body, int position)
    {
        if (position == 0)
        {
            return false;
        }

        string previous = body[position - 1];
        if (TypeName(previous))
        {
            return true;
        }

        return previous == "*" && position > 1 && (TypeName(body[position - 2]) || body[position - 2] == "*");
    }

    private bool TypeName(string token) => _types.Contains(token) || s_typeKeywords.Contains(token);

    // Whether a name is the member designator of an offsetof, as va_data is in offsetof(varattrib_1b_e, va_data).
    private static bool Designator(string[] body, int position)
    {
        int depth = 0;
        for (int index = position - 1; index >= 0; index--)
        {
            string token = body[index];
            if (token is ")" or "]")
            {
                depth++;
            }
            else if (token is "(" or "[")
            {
                if (depth == 0)
                {
                    return token == "(" && index > 0 && body[index - 1] is "__builtin_offsetof" or "offsetof" && Comma(body, index, position);
                }

                depth--;
            }
        }

        return false;
    }

    // Whether a top-level comma of the parenthesized list opening at open comes before position.
    private static bool Comma(string[] body, int open, int position)
    {
        int depth = 0;
        for (int index = open + 1; index < position; index++)
        {
            depth += body[index] switch
            {
                "(" or "[" => 1,
                ")" or "]" => -1,
                _ => 0,
            };
            if (depth == 0 && body[index] == ",")
            {
                return true;
            }
        }

        return false;
    }

    private static bool Balanced(string[] body)
    {
        int parentheses = 0;
        int braces = 0;
        foreach (string token in body)
        {
            parentheses += token switch
            {
                "(" => 1,
                ")" => -1,
                _ => 0,
            };
            braces += token switch
            {
                "{" => 1,
                "}" => -1,
                _ => 0,
            };
            if (parentheses < 0 || braces < 0)
            {
                return false;
            }
        }

        return parentheses == 0 && braces == 0;
    }

    private static NativeMacroShape Skipped(string name, string file, string reason) => new(name, file, [], NativeMacroKind.Expression, false, reason, true);

    private static NativeMacroKind Kind(string[] body)
    {
        if (body.Contains("return"))
        {
            return NativeMacroKind.Return;
        }

        if (body.Length > 0 && body[0] is "do" or "if" or "for" or "while" or "switch" or "{")
        {
            return NativeMacroKind.Statement;
        }

        int depth = 0;
        foreach (string token in body)
        {
            depth += token switch
            {
                "(" or "[" => 1,
                ")" or "]" => -1,
                _ => 0,
            };
            if (depth == 0 && token == ";")
            {
                return NativeMacroKind.Statement;
            }
        }

        return NativeMacroKind.Expression;
    }

    /// <summary>
    /// Reads an operand's uses: whether the macro assigns to it, increments it or takes its address, which needs a place,
    /// and the records whose members it reads or the casts it goes through, which suggest its C type.
    /// </summary>
    private NativeMacroParameter Parameter(string name, string placeholder, string[] body, bool capture, string file)
    {
        bool place = false;
        bool value = false;
        var casts = new List<string>();
        var chains = new List<List<string>>();
        for (int position = 0; position < body.Length; position++)
        {
            if (body[position] != placeholder || position > 0 && body[position - 1] is "->" or ".")
            {
                continue;
            }

            // The operand with any parentheses around it.
            int start = position;
            int end = position;
            while (start > 0 && end + 1 < body.Length && body[start - 1] == "(" && body[end + 1] == ")")
            {
                start--;
                end++;
            }

            string before = start > 0 ? body[start - 1] : string.Empty;
            string after = end + 1 < body.Length ? body[end + 1] : string.Empty;
            if (s_assignments.Contains(after) || after is "++" or "--" || before is "++" or "--" ||
                before == "&" && (start < 2 || !Operand(body[start - 2])))
            {
                place = true;
            }

            // A member of a dereferenced operand, as in (*(X)).data, is a member through a pointer, as X->data is.
            bool dereferenced = false;
            if (before == "*" && (start < 2 || !Operand(body[start - 2])))
            {
                int outer = start - 1;
                int close = end;
                while (outer > 0 && close + 1 < body.Length && body[outer - 1] == "(" && body[close + 1] == ")")
                {
                    outer--;
                    close++;
                }

                if (close + 1 < body.Length && body[close + 1] == "." && close > end)
                {
                    dereferenced = true;
                    end = close;
                    after = "->";
                }
            }

            if (after is "->" or "." && end + 2 < body.Length)
            {
                // A member of a record operand is a member of the caller's object, so the operand is passed by address.
                value |= after == "." && !dereferenced;
                // A subscript, as in fcinfo->args[n].value, steps into the member's elements; "[]" marks it in the chain.
                var chain = new List<string>();
                int access = end + 1;
                while (access + 1 < body.Length)
                {
                    if (body[access] is "->" or ".")
                    {
                        chain.Add(body[access + 1]);
                        access += 2;
                    }
                    else if (body[access] == "[" && chain.Count > 0 && Closing(body, access) is int close and > 0)
                    {
                        chain.Add("[]");
                        access = close + 1;
                    }
                    else
                    {
                        break;
                    }
                }

                chains.Add(chain);
            }

            if (before == ")" && Cast(body, start - 1) is string cast && !casts.Contains(cast))
            {
                casts.Add(cast);
            }
        }

        // A record must have every member chain the macro reads from the operand; the records its own header declares come first.
        var candidates = new List<string>();
        bool local = false;
        if (chains.Count > 0 && _recordsByField.TryGetValue(chains[0][0], out List<AstRecord>? records))
        {
            foreach (AstRecord record in records.OrderBy(record => Local(record, file) ? 0 : 1)
                .Where(record => _recordNames.ContainsKey(record.Id) && chains.All(chain => Follows(record, chain, 0))))
            {
                string spelled = _recordNames[record.Id];
                local |= candidates.Count == 0 && Local(record, file);
                candidates.Add(value ? spelled : spelled + " *");
            }
        }

        if (candidates.Count == 1 || candidates.Count > 1 && local)
        {
            _certain.Add((name, candidates[0]));
        }
        else if (candidates.Count > 1)
        {
            _uncertain.Add((_macro, name));
        }

        candidates.AddRange(casts.Where(cast => !candidates.Contains(cast)));
        // A parameter named like an identifier the expansion uses would hide it, so the wrapper renames that formal.
        bool collides = !capture && body.Contains(name);
        return new NativeMacroParameter(name, capture, place || value, candidates, collides);
    }

    private static bool Local(AstRecord record, string file)
        => record.File is string declared && declared.Replace('\\', '/').EndsWith("/" + file, StringComparison.Ordinal);

    // Whether a token ends an operand, which makes a following & or * binary.
    private static bool Operand(string token)
        => token is ")" or "]" || token.Length > 0 && (char.IsLetterOrDigit(token[^1]) || token[^1] is '_' or '\'' or '"');

    private bool Follows(AstRecord record, List<string> chain, int index)
    {
        if (record.Fields.FirstOrDefault(field => field.Name == chain[index]) is not AstField field)
        {
            return false;
        }

        NativeCType type = field.Type;
        index++;
        if (index < chain.Count && chain[index] == "[]")
        {
            // Only an array or pointer member can be subscripted.
            if (Element(type) is not NativeCType element)
            {
                return false;
            }

            type = element;
            index++;
        }

        if (index == chain.Count)
        {
            return true;
        }

        return Record(type) is not AstRecord next || Follows(next, chain, index);
    }

    private NativeCType? Element(NativeCType type)
    {
        for (int depth = 0; depth < 16; depth++)
        {
            switch (type)
            {
                case NativeCPointer pointer:
                    return pointer.Element;
                case NativeCArray array:
                    return array.Element;
                case NativeCTypedef typedef when _ast.Typedefs.FirstOrDefault(value => value.Name == typedef.Name) is AstTypedef found:
                    type = found.Type;
                    break;
                default:
                    return null;
            }
        }

        return null;
    }

    private AstRecord? Record(NativeCType type)
    {
        for (int depth = 0; depth < 16; depth++)
        {
            switch (type)
            {
                // A forward declaration stands for the record its tag completes, whichever declaration Clang relates it to.
                case NativeCTag tag when _ast.Records.TryGetValue(tag.Declaration, out AstRecord? record):
                    return !record.IsComplete && record.Name.Length != 0 &&
                        _complete.TryGetValue((record.IsUnion, record.Name), out AstRecord? complete) ? complete : record;
                case NativeCPointer pointer:
                    type = pointer.Element;
                    break;
                case NativeCArray array:
                    type = array.Element;
                    break;
                case NativeCTypedef typedef when _ast.Typedefs.FirstOrDefault(value => value.Name == typedef.Name) is AstTypedef found:
                    type = found.Type;
                    break;
                default:
                    return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the type of a cast that ends at <paramref name="close"/>: an arithmetic type is the operand's own candidate,
    /// and a pointer cast accepts any data pointer.
    /// </summary>
    private string? Cast(string[] body, int close)
    {
        int open = close - 1;
        while (open >= 0 && body[open] != "(")
        {
            string token = body[open];
            // A type operand's placeholder names a type, as castNode's _type_ does in (_type_ *) (nodeptr).
            if (!(token == "*" || s_typeKeywords.Contains(token) || _types.Contains(token) || _typePlaceholders.Contains(token) ||
                open > 0 && body[open - 1] is "struct" or "union" or "enum"))
            {
                return null;
            }

            open--;
        }

        if (open < 0 || open == close - 1)
        {
            return null;
        }

        // A parenthesized expression that ends in a name, such as (a + b), is no cast; every token must belong to a type.
        string[] type = body[(open + 1)..close];
        return type.Contains("*") ? "void *" : string.Join(' ', type);
    }

    /// <summary>
    /// Says whether an expression is provably a truth value, as pgrx returns a Rust <c>bool</c> for one: a comparison, a
    /// logical operator or negation, a cast to <c>bool</c>, a comma expression ending in one, a conditional whose results
    /// both are (with 0 or 1 standing for either), <c>likely</c> or <c>unlikely</c> of one, or a macro that is one.
    /// </summary>
    private bool Truth(string[] tokens, HashSet<string> visiting)
    {
        while (tokens.Length >= 2 && tokens[0] == "(" && Closing(tokens, 0) == tokens.Length - 1)
        {
            tokens = tokens[1..^1];
        }

        if (tokens.Length == 0)
        {
            return false;
        }

        List<int> commas = TopLevel(tokens, static (token, _) => token == ",");
        if (commas.Count > 0)
        {
            return Truth(tokens[(commas[^1] + 1)..], visiting);
        }

        if (TopLevel(tokens, static (token, _) => s_assignments.Contains(token)).Count > 0)
        {
            return false;
        }

        List<int> questions = TopLevel(tokens, static (token, _) => token == "?");
        if (questions.Count > 0)
        {
            int question = questions[0];
            int colon = Colon(tokens, question);
            if (colon < 0)
            {
                return false;
            }

            string[] whenTrue = tokens[(question + 1)..colon];
            string[] whenFalse = tokens[(colon + 1)..];
            bool trueTruth = Truth(whenTrue, visiting);
            bool falseTruth = Truth(whenFalse, visiting);
            // 0 or 1 may stand for either result of a conditional whose other result is a truth value.
            bool falseResult = falseTruth || Bit(whenFalse);
            bool trueResult = trueTruth || Bit(whenTrue);
            return (trueTruth || falseTruth) && falseResult && trueResult;
        }

        if (TopLevel(tokens, static (token, _) => token is "||" or "&&").Count > 0)
        {
            return true;
        }

        if (TopLevel(tokens, (token, position) => token is "|" or "^" || token == "&" && position > 0 && Operand(tokens[position - 1])).Count > 0)
        {
            return false;
        }

        if (TopLevel(tokens, static (token, _) => s_comparisons.Contains(token)).Count > 0)
        {
            return true;
        }

        if (TopLevel(tokens, (token, position) => token is "<<" or ">>" or "+" or "-" or "*" or "/" or "%" && position > 0 &&
            Operand(tokens[position - 1])).Count > 0)
        {
            return false;
        }

        if (tokens[0] == "!")
        {
            return true;
        }

        if (tokens[0] == "(" && Closing(tokens, 0) is int close and > 0)
        {
            string[] type = tokens[1..close];
            return type.Length == 1 && type[0] is "bool" or "_Bool";
        }

        if (tokens.Length >= 3 && tokens[1] == "(" && Closing(tokens, 1) == tokens.Length - 1)
        {
            string callee = tokens[0];
            string[] arguments = tokens[2..^1];
            if (callee is "likely" or "unlikely")
            {
                return Truth(arguments, visiting);
            }

            if (_macros.TryGetValue(callee, out AstMacro? macro) && macro.IsFunctionLike && visiting.Add(callee))
            {
                if (!_truth.TryGetValue(callee, out bool truth))
                {
                    string[] original = Original(macro);
                    truth = Kind(original) == NativeMacroKind.Expression && Truth(original, visiting);
                    _truth[callee] = truth;
                }

                visiting.Remove(callee);
                return truth;
            }
        }

        return false;
    }

    private static bool Bit(string[] tokens)
    {
        while (tokens.Length >= 2 && tokens[0] == "(" && tokens[^1] == ")")
        {
            tokens = tokens[1..^1];
        }

        return tokens.Length == 1 && tokens[0] is "0" or "1";
    }

    private static int Closing(string[] tokens, int open)
    {
        int depth = 0;
        for (int position = open; position < tokens.Length; position++)
        {
            depth += tokens[position] switch
            {
                "(" or "[" or "{" => 1,
                ")" or "]" or "}" => -1,
                _ => 0,
            };
            if (depth == 0)
            {
                return position;
            }
        }

        return -1;
    }

    private static int Colon(string[] tokens, int question)
    {
        int depth = 0;
        int nested = 0;
        for (int position = question + 1; position < tokens.Length; position++)
        {
            string token = tokens[position];
            depth += token switch
            {
                "(" or "[" or "{" => 1,
                ")" or "]" or "}" => -1,
                _ => 0,
            };
            if (depth == 0 && token == "?")
            {
                nested++;
            }
            else if (depth == 0 && token == ":")
            {
                if (nested == 0)
                {
                    return position;
                }

                nested--;
            }
        }

        return -1;
    }

    private static List<int> TopLevel(string[] tokens, Func<string, int, bool> match)
    {
        var positions = new List<int>();
        int depth = 0;
        for (int position = 0; position < tokens.Length; position++)
        {
            string token = tokens[position];
            depth += token switch
            {
                "(" or "[" or "{" => 1,
                ")" or "]" or "}" => -1,
                _ => 0,
            };
            if (depth == 0 && match(token, position))
            {
                positions.Add(position);
            }
        }

        return positions;
    }
}

/// <summary>
/// The kinds of function-like macro body.
/// </summary>
internal enum NativeMacroKind
{
    /// <summary>
    /// An expression, whose value the wrapper returns.
    /// </summary>
    Expression,

    /// <summary>
    /// Statements, which yield nothing.
    /// </summary>
    Statement,

    /// <summary>
    /// Statements that return from the function that uses the macro; the wrapper returns that value.
    /// </summary>
    Return,
}

/// <summary>
/// An operand of a function-like macro.
/// </summary>
/// <param name="Name">The formal, or the caller's identifier the macro reads.</param>
/// <param name="IsCapture">Whether the macro reads the identifier from its caller, as many read <c>fcinfo</c>.</param>
/// <param name="IsPlace">Whether the macro assigns to the operand, increments it or takes its address.</param>
/// <param name="Candidates">The C types its uses suggest, most specific first.</param>
/// <param name="Collides">Whether the expansion uses an identifier spelled like the formal.</param>
/// <param name="Operand">Whether the operand is a value, or a type the caller names.</param>
internal sealed record NativeMacroParameter(string Name, bool IsCapture, bool IsPlace, IReadOnlyList<string> Candidates, bool Collides = false,
    NativeMacroOperand Operand = NativeMacroOperand.Value);

/// <summary>
/// What a macro's operand is.
/// </summary>
internal enum NativeMacroOperand
{
    /// <summary>
    /// A value.
    /// </summary>
    Value,

    /// <summary>
    /// A type, which the macro sizes or casts to.
    /// </summary>
    Type,

    /// <summary>
    /// A node type, whose name the macro also pastes into its node tag.
    /// </summary>
    NodeType,

    /// <summary>
    /// A member's name, which the macro passes to offsetof; the caller passes the member's byte offset.
    /// </summary>
    Offset,

    /// <summary>
    /// A value that sizeof measures, which the caller passes by address with its type's size.
    /// </summary>
    Sized,
}

/// <summary>
/// The shape of a function-like macro.
/// </summary>
/// <param name="Name">The macro's name.</param>
/// <param name="File">The header that defines it, relative to the include root.</param>
/// <param name="Parameters">Its formals, then the identifiers it reads from its caller.</param>
/// <param name="Kind">Whether it is an expression, statements, or statements that return.</param>
/// <param name="IsTruth">Whether its value is provably a truth value.</param>
/// <param name="Skip">Why it can't be wrapped, or null.</param>
/// <param name="IsFunctionLike">Whether the macro takes arguments; an object-like one is wrapped as a call with none.</param>
internal sealed record NativeMacroShape(string Name, string File, IReadOnlyList<NativeMacroParameter> Parameters, NativeMacroKind Kind,
    bool IsTruth, string? Skip, bool IsFunctionLike)
{
    /// <summary>
    /// Gets the expansion a wrapper runs in place of the macro, for one that takes a member's offset, or null.
    /// </summary>
    public string? Expansion { get; init; }
}

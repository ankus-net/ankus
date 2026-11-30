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
        NativeCTokenKind[] bodyKinds = [.. expansion.Tokens.Select(static token => token.Kind)];
        string[] placeholders = [.. formals.Select(static (_, index) => NativeBindingMacroExpansions.Formal + index.ToString(System.Globalization.CultureInfo.InvariantCulture))];
        // A formal pasted into T_, as IsA and castNode paste a node type into its tag, or cast to as a pointer, as palloc_object
        // casts to its type, names a type. Any other paste needs the caller's spelling.
        var operands = new NativeMacroOperand[formals.Count];
        bool[] measured = new bool[formals.Count];
        int[] uses = new int[formals.Count];
        int[] measures = new int[formals.Count];
        bool[] subscripted = new bool[formals.Count];
        var offsets = new List<(int Start, int End, int Formal)>();
        for (int position = 0; position < body.Length; position++)
        {
            string token = body[position];
            if (bodyKinds[position] != NativeCTokenKind.Identifier || !token.Contains(NativeBindingMacroExpansions.Formal, StringComparison.Ordinal))
            {
                continue;
            }

            int pasted = Array.IndexOf(placeholders, token.StartsWith("T_", StringComparison.Ordinal) ? token[2..] : string.Empty);
            if (pasted >= 0)
            {
                operands[pasted] = NativeMacroOperand.NodeType;
                continue;
            }

            int formal = Array.IndexOf(placeholders, token);
            if (formal < 0)
            {
                return Skipped(name, file, "pastes an operand into a name");
            }

            // A member named in offsetof, as proclist_push_head names its link member, is passed as that member's offset.
            if (position >= 4 && body[position - 1] == "," && position + 1 < body.Length && body[position + 1] == ")" &&
                body[position - 3] == "(" && body[position - 4] is "__builtin_offsetof" or "offsetof")
            {
                operands[formal] = NativeMacroOperand.Offset;
                offsets.Add((position - 4, position + 1, formal));
                continue;
            }

            if (position > 0 && body[position - 1] is "->" or ".")
            {
                return Skipped(name, file, $"reads the member its operand {formals[formal]} names, which needs the caller's spelling");
            }

            // An operand that sizeof measures, as memcpy's length in VARATT_EXTERNAL_GET_POINTER, needs its caller's own type.
            int before = position - 1;
            int after = position + 1;
            while (before >= 0 && after < body.Length && body[before] == "(" && body[after] == ")")
            {
                before--;
                after++;
            }

            uses[formal]++;
            if (before >= 0 && body[before] == "sizeof")
            {
                measured[formal] = true;
                measures[formal]++;
            }

            subscripted[formal] |= after < body.Length && body[after] == "[";

            int open = position > 0 && body[position - 1] == "const" ? position - 2 : position - 1;
            if (open >= 0 && body[open] == "(" && position + 2 < body.Length && body[position + 1] == "*" && body[position + 2] == ")" &&
                operands[formal] == NativeMacroOperand.Value)
            {
                operands[formal] = NativeMacroOperand.Type;
            }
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

        var locals = new HashSet<string>(StringComparer.Ordinal);
        var captures = new List<string>();
        for (int position = 0; position < body.Length; position++)
        {
            if (bodyKinds[position] != NativeCTokenKind.Identifier)
            {
                continue;
            }

            string identifier = body[position];
            string previous = position > 0 ? body[position - 1] : string.Empty;
            if (identifier.Contains(NativeBindingMacroExpansions.Formal, StringComparison.Ordinal) || previous is "->" or "." or "struct" or "union" or "enum" || _known.Contains(identifier) ||
                identifier.StartsWith("__", StringComparison.Ordinal) || locals.Contains(identifier) || captures.Contains(identifier) ||
                Designator(body, position))
            {
                continue;
            }

            // A declaration names a local: a type name, or a pointer declarator after one, comes before it.
            if (Declared(body, position))
            {
                locals.Add(identifier);
                continue;
            }

            if (position + 1 < body.Length && body[position + 1] == "(")
            {
                if (_unknownCalls)
                {
                    continue;
                }

                return Skipped(name, file, $"calls {identifier}, which the headers don't declare");
            }

            if (position + 1 < body.Length && body[position + 1] == ":" && (position == 0 || body[position - 1] is ";" or "{" or "}"))
            {
                // A label.
                continue;
            }

            captures.Add(identifier);
        }

        _typePlaceholders.Clear();
        for (int index = 0; index < formals.Count; index++)
        {
            if (operands[index] is NativeMacroOperand.Type or NativeMacroOperand.NodeType)
            {
                _typePlaceholders.Add(placeholders[index]);
            }
        }

        var parameters = new List<NativeMacroParameter>();
        for (int index = 0; index < formals.Count; index++)
        {
            NativeMacroParameter parameter = operands[index] == NativeMacroOperand.Value
                ? Parameter(formals[index], placeholders[index], body, capture: false, file)
                : new NativeMacroParameter(formals[index], false, false, [], false, operands[index]);
            // An operand the macro only measures, as PointerIsAligned measures its type, is a type; one it also uses, as
            // VARATT_EXTERNAL_GET_POINTER copies into its operand, is the caller's value of a type the caller names. A
            // subscripted one, as lengthof divides by its first element, needs its element type too.
            if (measured[index] && parameter.Operand == NativeMacroOperand.Value && parameter.Candidates.Count == 0)
            {
                if (subscripted[index])
                {
                    return Skipped(name, file, $"measures the elements of its operand {formals[index]}, which needs the caller's array type");
                }

                parameter = parameter with
                {
                    Operand = measures[index] == uses[index] ? NativeMacroOperand.Type : NativeMacroOperand.Sized,
                    IsPlace = false,
                };
            }

            parameters.Add(parameter);
        }

        // A macro that takes a member's offset runs as its expansion, with the offset in place of offsetof.
        string? expansionText = null;
        if (offsets.Count > 0)
        {
            var text = new List<string>();
            int position = 0;
            while (position < body.Length)
            {
                if (offsets.FirstOrDefault(offset => offset.Start == position) is { End: > 0 } offset)
                {
                    text.Add(NativeBindingMacroExpansions.Offset + offset.Formal.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    position = offset.End + 1;
                }
                else
                {
                    text.Add(body[position++]);
                }
            }

            expansionText = string.Join(' ', text);
        }

        foreach (string capture in captures)
        {
            parameters.Add(Parameter(capture, capture, body, capture: true, file));
        }

        bool truth = kind == NativeMacroKind.Expression && _macros.TryGetValue(name, out AstMacro? macro) && Truth(Original(macro), [name]);
        return new NativeMacroShape(name, file, parameters, kind, truth, null, expansion.Formals is not null) { Expansion = expansionText };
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

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ankus.Build;

/// <summary>
/// Types PostgreSQL's function-like macros so each can become a C function, as pgrx 0.20 generates a Rust macro for each
/// macro it can type. The compiler is the oracle: every untyped operand starts as a distinct placeholder struct, whose
/// diagnostics name the type the macro needs (the parameter it is passed to, the value it is compared with or assigned
/// to), and the types its member accesses and casts suggest are tried first. A macro is wrapped only once a probe
/// compiles with no error, and its result type is the one the compiler reports.
/// </summary>
internal static partial class NativeBindingMacroFunctions
{
    private const string Probe = "ankus_macro_probe_";
    private const string Hole = "ankus_hole_";
    private const string ResultMarker = "struct ankus_result_type";
    private const int Rounds = 24;

    // The probes are never called, which a build that turns warnings into errors reports.
    private const string Unused = "#define ANKUS_PROBE __attribute__((unused))";

    // The overload families of an operand the macro only computes with, which C# picks by the caller's value.
    private static readonly (string Suffix, string Type)[] s_families = [("int64", "int64"), ("uint64", "uint64"), ("double", "double")];

    // A dereferenced operand's pointee is read through the pointer, so its families are the ones C# callers hold pointers to.
    private static readonly (string Suffix, string Type)[] s_pointees =
        [("char", "char"), ("uchar", "unsigned char"), ("int64", "int64"), ("uint64", "uint64")];

    // Conversions C allows with a warning are errors for a wrapper, so that an operand's type is the one the macro needs.
    private static readonly string[] s_strict =
    [
        "-Werror=incompatible-pointer-types", "-Werror=int-conversion", "-Werror=int-to-pointer-cast", "-Werror=pointer-to-int-cast",
        "-Werror=incompatible-function-pointer-types", "-Werror=return-type", "-Werror=implicit-function-declaration",
        "-Werror=incompatible-pointer-types-discards-qualifiers",
    ];

    /// <summary>
    /// Types each macro and returns the wrappers that compile, and why the others can't be wrapped.
    /// </summary>
    /// <param name="compiler">The Clang frontend.</param>
    /// <param name="options">The frontend's language, include and target options, including syntax-only compilation.</param>
    /// <param name="headers">The header manifest's source.</param>
    /// <param name="shapes">The macros' shapes.</param>
    /// <param name="directory">A scratch directory.</param>
    /// <param name="cancellationToken">Cancels the frontend.</param>
    /// <returns>The wrappers, and each skipped macro's reason.</returns>
    internal static async Task<NativeMacroInference> InferAsync(string compiler, IReadOnlyList<string> options, string headers,
        IReadOnlyList<NativeMacroShape> shapes, string directory, CancellationToken cancellationToken)
    {
        var skips = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var states = new List<State>();
        foreach (NativeMacroShape shape in shapes)
        {
            if (shape.Skip is string reason)
            {
                skips[shape.Name] = reason;
            }
            else if (shape.Parameters.FirstOrDefault(static parameter => parameter.IsCapture && parameter.IsPlace) is NativeMacroParameter capture)
            {
                skips[shape.Name] = $"assigns to {capture.Name}, which it reads from its caller";
            }
            else
            {
                states.Add(new State(shape));
            }
        }

        int width = shapes.Count == 0 ? 0 : shapes.Max(static shape => shape.Parameters.Count);
        for (int round = 0; round < Rounds && states.Any(static state => state.Result is null && state.Skip is null); round++)
        {
            List<State> pending = [.. states.Where(static state => state.Result is null && state.Skip is null)];
            (string source, Dictionary<int, State> lines) = Probes(headers, width, pending);
            Dictionary<State, List<string>> errors = await CompileAsync(compiler, options, source, lines, directory, "macro-functions",
                cancellationToken);
            foreach (State state in pending)
            {
                state.Advance(errors.TryGetValue(state, out List<string>? messages) ? messages : []);
            }
        }

        foreach (State state in states.Where(static state => state.Result is null && state.Skip is null))
        {
            state.Skip = "has no consistent operand types";
        }

        // pgrx's macros take any integer or floating-point type where the C macro only computes with an operand, so each
        // such macro gets an overload per family that compiles, in place of the int the probes settled on.
        List<State> generic = [.. states.Where(static state => state.Result is not null && state.IsGeneric)];
        if (generic.Count > 0)
        {
            List<State> variants = [.. generic.SelectMany(static state => (state.Dereferences ? s_pointees : s_families)
                .Select(family => state.Variant(family.Suffix, family.Type)))];
            (string variantSource, Dictionary<int, State> variantLines) = Probes(headers, width, variants);
            Dictionary<State, List<string>> variantErrors = await CompileAsync(compiler, options, variantSource, variantLines, directory,
                "macro-variants", cancellationToken);
            foreach (State variant in variants)
            {
                variant.Validate(variantErrors.TryGetValue(variant, out List<string>? messages) ? messages : []);
            }

            foreach (State state in generic)
            {
                List<State> accepted = [.. variants.Where(variant => variant.Shape == state.Shape && variant.Result is not null)];
                if (accepted.Count > 0)
                {
                    states[states.IndexOf(state)] = accepted[0];
                    states.AddRange(accepted.Skip(1));
                }
            }
        }

        // Every wrapper must compile as a function with the strict conversions, which also rejects a return on only some paths.
        List<State> typed = [.. states.Where(static state => state.Result is not null)];
        StringBuilder wrappers = new StringBuilder(headers).AppendLine().AppendLine(Unused);
        foreach (string prelude in states.Where(static state => state.Result is not null).Select(static state => state.Prelude()).Distinct(StringComparer.Ordinal))
        {
            wrappers.Append(prelude);
        }

        int wrapperLine = wrappers.ToString().Count(static character => character == '\n') + 1;
        var wrapperLines = new Dictionary<int, State>();
        foreach (State state in typed)
        {
            wrapperLines[wrapperLine++] = state;
            wrappers.Append("static ANKUS_PROBE ").Append(state.Wrapper().Replace('\n', ' ')).AppendLine();
        }

        Dictionary<State, List<string>> wrapperErrors = await CompileAsync(compiler, options, wrappers.ToString(), wrapperLines, directory,
            "macro-wrappers", cancellationToken);
        var result = new List<NativeMacroWrapper>();
        foreach (State state in states)
        {
            if (state.Skip is string reason)
            {
                skips[state.Shape.Name] = reason;
            }
            else if (wrapperErrors.TryGetValue(state, out List<string>? messages) && messages.Count > 0)
            {
                skips[state.Symbol] = messages[0];
            }
            else
            {
                result.Add(new NativeMacroWrapper(state.Symbol, state.Result!, state.Parameters(), state.Body(), state.Shape.File, state.Shape.Name)
                {
                    Prelude = state.Prelude(),
                    Types = state.TypeOperands(),
                });
            }
        }

        return new NativeMacroInference(result, skips);
    }

    // A probe file: the headers, a placeholder struct per operand position, the result marker, the node tags type operands
    // paste, then one probe per line.
    private static (string Source, Dictionary<int, State> Lines) Probes(string headers, int width, IReadOnlyList<State> states)
    {
        StringBuilder source = new StringBuilder(headers).AppendLine().AppendLine(Unused);
        for (int index = 0; index < width; index++)
        {
            source.Append("struct ").Append(Hole).Append(index).AppendLine(" { int ankus_unused; };");
        }

        source.Append(ResultMarker).AppendLine(" { int ankus_unused; };");
        foreach (string prelude in states.Select(static state => state.Prelude()).Distinct(StringComparer.Ordinal))
        {
            source.Append(prelude);
        }

        int line = source.ToString().Count(static character => character == '\n') + 1;
        var lines = new Dictionary<int, State>();
        foreach (State state in states)
        {
            lines[line++] = state;
            source.AppendLine(state.ProbeSource());
        }

        return (source.ToString(), lines);
    }

    /// <summary>
    /// Types each macro whose other flavor is a function, as an assert-enabled build declares the assertion helpers a release
    /// build defines as macros, from that function's prototype and the macro's own operand names.
    /// </summary>
    /// <param name="prototypes">Each function's prototype, as Clang spells its type.</param>
    /// <param name="own">This flavor's typing.</param>
    /// <returns>A function for each macro whose operands the prototype matches.</returns>
    internal static IEnumerable<NativeMacroWrapper> Calls(IReadOnlyDictionary<string, string> prototypes, NativeMacroInference own)
    {
        foreach ((string name, string prototype) in prototypes)
        {
            List<NativeMacroWrapper> wrappers = [.. own.Wrappers.Where(wrapper => wrapper.Macro == name)];
            int open = prototype.IndexOf('(', StringComparison.Ordinal);
            if (wrappers.Count != 1 || open < 0 || !prototype.EndsWith(')') || wrappers[0].Types.Count != 0)
            {
                continue;
            }

            string result = prototype[..open].Trim();
            string[] types = [.. Split(prototype[(open + 1)..^1]).Where(static type => type != "void")];
            string[] names = [.. Split(wrappers[0].Parameters).Where(static parameter => parameter != "void")
                .Select(static parameter => IdentifierEnd().Match(parameter).Value)];
            if (types.Length != names.Length || names.Any(static parameter => parameter.Length == 0))
            {
                continue;
            }

            string uses = string.Concat(names.Select(static parameter => "(void)" + parameter + "; "));
            string invocation = name + "(" + string.Join(", ", names) + ")";
            yield return wrappers[0] with
            {
                Result = result,
                Parameters = types.Length == 0 ? "void" : string.Join(", ", types.Zip(names, Declare)),
                Body = uses + (result == "void" ? invocation + ";" : "return " + invocation + ";"),
            };
        }
    }

    // Splits a parameter list at its top-level commas.
    private static IEnumerable<string> Split(string list)
    {
        int depth = 0;
        int start = 0;
        for (int index = 0; index < list.Length; index++)
        {
            depth += list[index] switch
            {
                '(' => 1,
                ')' => -1,
                _ => 0,
            };
            if (depth == 0 && list[index] == ',')
            {
                yield return list[start..index].Trim();
                start = index + 1;
            }
        }

        if (list.Trim().Length != 0)
        {
            yield return list[start..].Trim();
        }
    }

    [GeneratedRegex(@"[A-Za-z_]\w*$")]
    private static partial Regex IdentifierEnd();

    /// <summary>
    /// Takes the other build flavor's functions for each macro they type differently, where every one of them compiles in
    /// this flavor too, so an assert-enabled and a release build of the same headers have the same methods.
    /// </summary>
    /// <param name="compiler">The Clang frontend.</param>
    /// <param name="options">This flavor's frontend options.</param>
    /// <param name="headers">The header manifest's source.</param>
    /// <param name="own">This flavor's typing.</param>
    /// <param name="other">The other flavor's typing.</param>
    /// <param name="directory">A scratch directory.</param>
    /// <param name="cancellationToken">Cancels the frontend.</param>
    /// <returns>The typing with the other flavor's functions where they apply.</returns>
    internal static async Task<NativeMacroInference> AdoptAsync(string compiler, IReadOnlyList<string> options, string headers,
        NativeMacroInference own, NativeMacroInference other, string directory, CancellationToken cancellationToken)
    {
        static string Key(IEnumerable<NativeMacroWrapper> wrappers)
            => string.Join('\n', wrappers.Select(static wrapper => wrapper.Name + " " + wrapper.Result + " " + wrapper.Parameters).Order(StringComparer.Ordinal));

        ILookup<string, NativeMacroWrapper> ownByMacro = own.Wrappers.ToLookup(static wrapper => wrapper.Macro, StringComparer.Ordinal);
        List<IGrouping<string, NativeMacroWrapper>> candidates = [.. other.Wrappers.GroupBy(static wrapper => wrapper.Macro, StringComparer.Ordinal)
            .Where(group => (ownByMacro.Contains(group.Key) || own.Skips.ContainsKey(group.Key)) && Key(group) != Key(ownByMacro[group.Key]))];
        if (candidates.Count == 0)
        {
            return own;
        }

        StringBuilder source = new StringBuilder(headers).AppendLine().AppendLine(Unused);
        foreach (string prelude in candidates.SelectMany(static group => group).Select(static wrapper => wrapper.Prelude).Distinct(StringComparer.Ordinal))
        {
            source.Append(prelude);
        }

        int line = source.ToString().Count(static character => character == '\n') + 1;
        var lines = new Dictionary<int, string>();
        foreach (NativeMacroWrapper wrapper in candidates.SelectMany(static group => group))
        {
            lines[line++] = wrapper.Macro;
            source.Append("static ANKUS_PROBE ").Append(wrapper.Result).Append(' ').Append(NativeBindingHeaderHelpers.WrapperPrefix).Append(wrapper.Name)
                .Append('(').Append(wrapper.Parameters).Append(") { ").Append(wrapper.Body.Replace('\n', ' ')).AppendLine(" }");
        }

        string path = Path.Join(directory, "macro-adopted.c");
        await File.WriteAllTextAsync(path, source.ToString(), cancellationToken);
        string output = await NativeBindingHeaderCommand.CompileAsync(compiler,
            [.. options, .. s_strict, "-Xclang", "-ferror-limit", "-Xclang", "0", path],
            Path.Join(directory, "macro-adopted.txt"), directory, cancellationToken, inspectBodies: true, allowErrors: true);
        var failed = new HashSet<string>(StringComparer.Ordinal);
        foreach (string text in output.Split('\n'))
        {
            int at = text.IndexOf("macro-adopted.c", StringComparison.OrdinalIgnoreCase);
            if (at < 0 || !text.Contains(": error: ", StringComparison.Ordinal))
            {
                continue;
            }

            string[] parts = text[(at + "macro-adopted.c".Length)..].Split([':', '(', ','], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
                lines.TryGetValue(number, out string? macro))
            {
                failed.Add(macro);
            }
        }

        HashSet<string> adopted = [.. candidates.Select(static group => group.Key).Where(macro => !failed.Contains(macro))];
        var skips = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach ((string name, string reason) in own.Skips.Where(skip => !adopted.Contains(skip.Key)))
        {
            skips[name] = reason;
        }

        return new NativeMacroInference(
            [.. own.Wrappers.Where(wrapper => !adopted.Contains(wrapper.Macro)),
                .. other.Wrappers.Where(wrapper => adopted.Contains(wrapper.Macro))],
            skips);
    }

    private static async Task<Dictionary<State, List<string>>> CompileAsync(string compiler, IReadOnlyList<string> options, string source,
        Dictionary<int, State> lines, string directory, string name, CancellationToken cancellationToken)
    {
        string path = Path.Join(directory, name + ".c");
        await File.WriteAllTextAsync(path, source, cancellationToken);
        string output = await NativeBindingHeaderCommand.CompileAsync(compiler,
            [.. options, .. s_strict, "-Xclang", "-ferror-limit", "-Xclang", "0", path],
            Path.Join(directory, name + ".txt"), directory, cancellationToken, inspectBodies: true, allowErrors: true);
        var errors = new Dictionary<State, List<string>>();
        string marker = name + ".c";
        foreach (string text in output.Split('\n'))
        {
            // Clang prints file:line:column, and clang-cl file(line,column).
            int at = text.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            int error = text.IndexOf(": error: ", StringComparison.Ordinal);
            if (at < 0 || error < 0)
            {
                continue;
            }

            string[] parts = text[(at + marker.Length)..].Split([':', '(', ','], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
                lines.TryGetValue(number, out State? state))
            {
                if (!errors.TryGetValue(state, out List<string>? messages))
                {
                    errors[state] = messages = [];
                }

                // Clang 22 names the type of sizeof and of a pointer difference with built-in sugar; earlier versions, and the
                // types C# maps, use the type it stands for, which the diagnostic gives after it.
                messages.Add(SizeSugar().Replace(text[(error + ": error: ".Length)..].Trim(), "'${type}'"));
            }
        }

        return errors;
    }

    /// <summary>
    /// Places a declarator in a C type spelling, inside the parentheses of a function pointer.
    /// </summary>
    /// <param name="type">The type, such as <c>int</c> or <c>void (*)(int)</c>.</param>
    /// <param name="name">The declarator.</param>
    /// <returns>The declaration.</returns>
    internal static string Declare(string type, string name)
    {
        int pointer = type.IndexOf("(*)", StringComparison.Ordinal);
        return pointer >= 0 ? type[..(pointer + 2)] + name + type[(pointer + 2)..]
            : type.EndsWith('*') ? type + name : type + " " + name;
    }

    // A builtin arithmetic type, such as a literal's int, says nothing about the type an operand is meant to have.
    private static bool Builtin(string type)
        => type is "int" or "unsigned int" or "long" or "unsigned long" or "long long" or "unsigned long long" or "short" or
            "unsigned short" or "char" or "signed char" or "unsigned char" or "double" or "float";

    // A result's own qualifiers have no effect on a value.
    private static string Unqualified(string type)
    {
        while (!type.Contains('*', StringComparison.Ordinal) && (type.StartsWith("const ", StringComparison.Ordinal) ||
            type.StartsWith("volatile ", StringComparison.Ordinal)))
        {
            type = type[(type.IndexOf(' ', StringComparison.Ordinal) + 1)..];
        }

        return type;
    }

    // An array operand is passed as a pointer to its first element, as a C function parameter adjusts it.
    private static string? Usable(string type)
    {
        if (type.Contains("(unnamed", StringComparison.Ordinal) || type.Contains("(anonymous", StringComparison.Ordinal) ||
            type.Contains(Hole, StringComparison.Ordinal) || type.Contains("ankus_result_type", StringComparison.Ordinal))
        {
            return null;
        }

        Match array = ArrayType().Match(type);
        return array.Success ? array.Groups[1].Value.TrimEnd() + " *" : type;
    }

    [GeneratedRegex(@"'(?:__size_t|__signed_size_t|__ptrdiff_t)' \(aka '(?<type>[^']+)'\)")]
    private static partial Regex SizeSugar();

    [GeneratedRegex(@"^(.*?)\s*\[\d*\]$")]
    private static partial Regex ArrayType();

    [GeneratedRegex(@"passing 'struct ankus_hole_(?<hole>\d+)(?<stars>(?: \*)*)' to parameter of (?:incompatible )?type '(?<type>[^']+)'")]
    private static partial Regex Passing();

    [GeneratedRegex(@"(?:initializing|assigning to) '(?<type>[^']+)'(?: \(aka '[^']+'\))? (?:with an expression of (?:incompatible )?type|from (?:incompatible type )?) ?'struct ankus_hole_(?<hole>\d+)(?<stars>(?: \*)*)'")]
    private static partial Regex Initializing();

    [GeneratedRegex(@"assigning to 'struct ankus_hole_(?<hole>\d+)' from incompatible type '(?<type>[^']+)'")]
    private static partial Regex AssignedFrom();

    [GeneratedRegex(@"returning 'struct ankus_hole_(?<hole>\d+)(?<stars>(?: \*)*)' from a function with (?:incompatible )?result type '(?<type>[^']+)'")]
    private static partial Regex Returning();

    [GeneratedRegex(@"invalid operands to binary expression \('(?<left>[^']+)'(?: \(aka '[^']+'\))? and '(?<right>[^']+)'")]
    private static partial Regex Operands();

    [GeneratedRegex(@"'struct ankus_hole_(?<hole>\d+)' (?:where arithmetic or pointer type is required|invalid\))|(?:used type|invalid argument type|operand of type) 'struct ankus_hole_(?<hole>\d+)'")]
    private static partial Regex Scalar();

    [GeneratedRegex(@"initializing 'struct ankus_result_type' with an expression of incompatible type '(?<type>[^']+)'|returning '(?<type>[^']+)'(?: \(aka '[^']+'\))? from a function with incompatible result type 'struct ankus_result_type'")]
    private static partial Regex ResultType();

    // The result type a probe's marker diagnostic reports, unless a placeholder makes the report incomplete.
    private static string? Reported(string message)
        => ResultType().Match(message) is { Success: true } typed && !message.Contains(Hole, StringComparison.Ordinal) ? typed.Groups["type"].Value : null;

    private static bool ReturnsNothing(string message) => VoidReturn().IsMatch(message);

    private static bool ReturnsOther(string message) => DatumReturn().IsMatch(message) && !message.Contains(Hole, StringComparison.Ordinal);

    // The type operand a result points to, which the wrapper returns as void *.
    private static string? PointsToType(string result) => TypeResult().Match(result) is { Success: true } typed ? typed.Groups["name"].Value : null;

    private static int Index(Group hole) => int.Parse(hole.Value, NumberStyles.None, CultureInfo.InvariantCulture);

    // The type a parameter, an initialization or a return requires of a placeholder, with the pointers the placeholder has.
    private static (int Hole, string Type, int Pointers)? Required(string message)
    {
        Regex[] patterns = [Passing(), Initializing(), Returning()];
        return patterns.Select(pattern => pattern.Match(message)).FirstOrDefault(static match => match.Success) is Match match
            ? (Index(match.Groups["hole"]), match.Groups["type"].Value, match.Groups["stars"].Length / 2) : null;
    }

    private static (int Hole, string Type)? Assigned(string message)
        => AssignedFrom().Match(message) is { Success: true } assigned ? (Index(assigned.Groups["hole"]), assigned.Groups["type"].Value) : null;

    // The operands of a binary operator, with each one's placeholder if it has one.
    private static (int? LeftHole, string Left, int? RightHole, string Right)? Paired(string message)
    {
        if (Operands().Match(message) is not { Success: true } operands)
        {
            return null;
        }

        string left = operands.Groups["left"].Value;
        string right = operands.Groups["right"].Value;
        Match leftHole = AnyHole().Match("'" + left + "'");
        Match rightHole = AnyHole().Match("'" + right + "'");
        return (leftHole.Success ? Index(leftHole.Groups["hole"]) : null, left, rightHole.Success ? Index(rightHole.Groups["hole"]) : null, right);
    }

    private static int? Dereferenced(string message) => Indirection().Match(message) is { Success: true } indirection ? Index(indirection.Groups["hole"]) : null;

    private static int? Arithmetic(string message)
        => Scalar().Match(message) is { Success: true } scalar ? int.Parse(scalar.Groups["hole"].Captures[^1].Value, NumberStyles.None, CultureInfo.InvariantCulture) : null;

    [GeneratedRegex(@"^ankus_type_(?<name>\w+) \*")]
    private static partial Regex TypeResult();

    [GeneratedRegex(@"non-void function '\w+' should return a value")]
    private static partial Regex VoidReturn();

    [GeneratedRegex(@"returning '[^']+'(?: \(aka '[^']+'\))? from a function with incompatible result type 'Datum'")]
    private static partial Regex DatumReturn();

    [GeneratedRegex(@"'struct ankus_hole_(?<hole>\d+)'")]
    private static partial Regex AnyHole();

    [GeneratedRegex(@"indirection requires pointer operand \('struct ankus_hole_(?<hole>\d+)' invalid\)|subscripted value is not an array, pointer, or vector.*'struct ankus_hole_(?<hole>\d+)'|incomplete type 'struct ankus_hole_(?<hole>\d+)' where a complete")]
    private static partial Regex Indirection();

    /// <summary>
    /// The typing of one macro across probe rounds.
    /// </summary>
    private sealed class State(NativeMacroShape shape)
    {
        // A type operand has no C type of its own; the wrapper takes its size, and its node tag, in its place.
        private readonly string?[] _types = [.. shape.Parameters.Select(static parameter => parameter.Operand != NativeMacroOperand.Value ? "size_t"
            : parameter.Candidates.Count > 0 ? parameter.Candidates[0] : null)];
        private string? _resultType;
        private readonly int[] _tried = new int[shape.Parameters.Count];
        private readonly List<(int Index, int Guess)> _guesses = [];
        private static readonly string[] s_guesses = ["int64", "void *", "char *", "double"];
        private readonly Dictionary<int, string[]> _alternatives = [];
        private readonly HashSet<int> _typed = [];
        private readonly HashSet<int> _changed = [];
        private readonly int[] _depth = new int[shape.Parameters.Count];
        private readonly bool[] _generic = new bool[shape.Parameters.Count];
        private ReturnMode _return = ReturnMode.Datum;

        internal NativeMacroShape Shape { get; } = shape;

        /// <summary>
        /// Gets the C type that replaces each operand the macro only uses arithmetically, or null for the macro's own typing.
        /// </summary>
        internal string? Family { get; private init; }

        internal bool IsGeneric => _generic.Any(static generic => generic);

        /// <summary>
        /// Gets the symbol that names this typing: the macro's name, with the family of a generic operand's overload.
        /// </summary>
        internal string Symbol => Family is null ? Shape.Name : Shape.Name + "__" + Family;

        /// <summary>
        /// Types every operand the macro only uses arithmetically as one family, so C# can overload the macro as pgrx's
        /// generic operands accept any integer or floating-point type.
        /// </summary>
        internal bool Dereferences => Enumerable.Range(0, _types.Length).Any(index => _generic[index] && _depth[index] > 0);

        internal State Variant(string suffix, string family)
        {
            var variant = new State(Shape) { Family = suffix };
            for (int index = 0; index < _types.Length; index++)
            {
                variant._types[index] = _generic[index] ? family + new string('*', _depth[index]).Replace("*", " *", StringComparison.Ordinal) : _types[index];
                variant._depth[index] = _depth[index];
            }

            variant._return = _return;
            return variant;
        }

        internal string? Result { get; private set; }

        internal string? Skip { get; set; }

        internal string ProbeSource() => new ProbeText(this).ProbeSource();

        internal string Parameters() => new ProbeText(this).Parameters(probe: false);

        internal string Body() => new ProbeText(this).Body();

        internal string Wrapper() => new ProbeText(this).Wrapper();

        internal string Prelude() => new ProbeText(this).Prelude();

        internal IReadOnlyList<NativeMacroTypeOperand> TypeOperands() => new ProbeText(this).TypeOperands();

        internal IReadOnlyList<string?> Types => _types;

        internal IReadOnlyList<int> Depth => _depth;

        internal string? ResultType => _resultType;

        internal ReturnMode Return => _return;

        /// <summary>
        /// Accepts a variant's probe when it compiles with no error but the expected result diagnostic.
        /// </summary>
        internal void Validate(List<string> messages)
        {
            string? result = null;
            foreach (string message in messages)
            {
                if (Reported(message) is string typed)
                {
                    result = typed;
                }
                else
                {
                    Skip = message;
                    return;
                }
            }

            Finish(result);
        }

        internal void Advance(List<string> messages)
        {
            var other = new List<string>();
            string? result = null;
            bool learned = false;
            // Each operand changes once a round, however many of its uses the compiler reports.
            _changed.Clear();
            foreach (string message in messages)
            {
                if (Reported(message) is string typed)
                {
                    result = typed;
                    continue;
                }

                if (Shape.Kind == NativeMacroKind.Return && ReturnsNothing(message) && _return != ReturnMode.Void)
                {
                    _return = ReturnMode.Void;
                    learned = true;
                    continue;
                }

                if (Shape.Kind == NativeMacroKind.Return && _return == ReturnMode.Datum && ReturnsOther(message))
                {
                    _return = ReturnMode.Marker;
                    learned = true;
                    continue;
                }

                other.Add(message);
            }

            // What a parameter, an initialization or a return requires decides an operand before what an operator suggests.
            bool[] strengths = [true, false];
            foreach (bool strong in strengths)
            {
                foreach (string message in other)
                {
                    learned |= Learn(message, strong);
                }

                if (learned)
                {
                    break;
                }
            }

            if (learned)
            {
                return;
            }

            if (other.Count > 0)
            {
                // A placeholder the diagnostics don't name, such as an array subscript, is guessed as each common type in turn.
                int hole = Array.IndexOf(_types, null);
                if (hole >= 0)
                {
                    _guesses.Add((hole, 0));
                    Guess(hole, 0);
                    return;
                }

                for (int last = _guesses.Count - 1; last >= 0; last--)
                {
                    (int index, int guess) = _guesses[last];
                    if (guess + 1 < Guesses(index))
                    {
                        _guesses[last] = (index, guess + 1);
                        Guess(index, guess + 1);
                        return;
                    }
                }

                // A suggested type that fails gives way to the next one, and the last to a placeholder whose diagnostics say more.
                for (int index = 0; index < _types.Length; index++)
                {
                    IReadOnlyList<string> candidates = Shape.Parameters[index].Candidates;
                    if (_types[index] is not null && _tried[index] < candidates.Count)
                    {
                        _tried[index]++;
                        _types[index] = _tried[index] < candidates.Count ? candidates[_tried[index]] : null;
                        return;
                    }
                }

                Skip = other[0];
                return;
            }

            // An operand the macro doesn't use, such as one only an assert-enabled build reads, compiles as a placeholder.
            int unused = Array.IndexOf(_types, null);
            if (unused >= 0)
            {
                _types[unused] = "int";
                return;
            }

            Finish(result);
        }

        private void Finish(string? result)
        {
            if (Shape.Kind == NativeMacroKind.Statement)
            {
                Result = "void";
            }
            else if (Shape.Kind == NativeMacroKind.Return && _return != ReturnMode.Marker)
            {
                Result = _return == ReturnMode.Void ? "void" : "Datum";
            }
            else if (result is not null && PointsToType(result) is string typed)
            {
                _resultType = typed;
                Result = "void *";
            }
            else if (result is not null && Usable(Unqualified(result)) is string usable)
            {
                Result = Shape.IsTruth ? "bool" : usable == "_Bool" ? "bool" : usable;
            }
            else
            {
                Skip = result is null ? "has no result type" : $"has result type {result}, which a function can't return";
            }
        }

        private void Guess(int index, int guess)
        {
            string type = _alternatives.TryGetValue(index, out string[]? alternatives) ? alternatives[guess] : s_guesses[guess];
            _types[index] = type + new string('*', _depth[index]).Replace("*", " *", StringComparison.Ordinal);
            _generic[index] = !type.Contains('*', StringComparison.Ordinal) && !_typed.Contains(index);
        }

        private int Guesses(int index) => _alternatives.TryGetValue(index, out string[]? alternatives) ? alternatives.Length : s_guesses.Length;

        // Types an operand from the other operand of a binary operator: a builtin arithmetic type, or none, leaves it only
        // computed with; a pointer is tried before an integer offset; another type is the operand's own.
        private bool Beside(int index, string? other)
        {
            if (index >= _types.Length || _types[index] is not null)
            {
                return false;
            }

            if (other is not null && other.Contains('*', StringComparison.Ordinal) && Usable(other) is string pointer)
            {
                _alternatives[index] = [pointer, "int64"];
                _typed.Add(index);
                _guesses.Add((index, 0));
                Guess(index, 0);
                return true;
            }

            return Set(index, other is null || Builtin(other) ? "int64" : other, generic: other is null || Builtin(other));
        }

        // Applies what a placeholder's diagnostic says about the type the macro needs.
        private bool Learn(string message, bool strong)
        {
            if (strong)
            {
                // A pointer to a placeholder, from a dereferenced operand or the address of one, matches the type the diagnostic
                // names with as many pointers removed.
                return Required(message) is (int hole, string type, int pointers) && Set(hole, type, generic: false, pointers);
            }

            // An operand assigned an arithmetic value of a builtin type, such as int, only has that type through the expression.
            if (Assigned(message) is (int assignedHole, string assignedType) && Set(assignedHole, assignedType, Builtin(assignedType)))
            {
                return true;
            }

            if (Paired(message) is var (leftHole, left, rightHole, right))
            {
                // An operand beside a pointer is compared with or subtracted from it, or offsets it: the pointer's type comes
                // first, and an integer next.
                bool changed = false;
                if (leftHole is int leftIndex)
                {
                    changed |= Beside(leftIndex, rightHole is null ? right : null);
                }

                if (rightHole is int rightIndex)
                {
                    changed |= Beside(rightIndex, leftHole is null ? left : null);
                }

                return changed;
            }

            // An operand the macro dereferences points to a placeholder, whose own diagnostics then name the pointee.
            if (Dereferenced(message) is int pointer && pointer < _types.Length && _types[pointer] is null && _depth[pointer] < 3 && _changed.Add(pointer))
            {
                _depth[pointer]++;
                return true;
            }

            return Arithmetic(message) is int scalar && Set(scalar, "int64", generic: true);
        }

        private bool Set(int index, string type, bool generic, int pointers = 0)
        {
            if (index >= _types.Length || _types[index] is not null || Usable(type) is not string usable)
            {
                return false;
            }

            for (int pointer = 0; pointer < pointers; pointer++)
            {
                if (!usable.EndsWith('*'))
                {
                    return false;
                }

                usable = usable[..^1].TrimEnd();
            }

            // A pointer that only needs to be some pointer, such as one passed as void *, says nothing about its target.
            if (usable is "void" or "const void" or "volatile void" or "const volatile void")
            {
                return false;
            }

            _types[index] = usable + new string('*', _depth[index]).Replace("*", " *", StringComparison.Ordinal);
            _generic[index] = generic;
            return true;
        }

    }

    /// <summary>
    /// Writes the C that probes a macro's typing and the function that runs it.
    /// </summary>
    private sealed class ProbeText(State state)
    {
        private NativeMacroShape Shape => state.Shape;

        private IReadOnlyList<string?> Types => state.Types;

        private IReadOnlyList<int> Depth => state.Depth;

        private string? ResultType => state.ResultType;

        private ReturnMode Return => state.Return;

        internal string ProbeSource()
        {
            string parameters = Parameters(probe: true);
            string uses = Uses();
            string invocation = Invocation();
            return Shape.Kind switch
            {
                NativeMacroKind.Expression =>
                    $"static ANKUS_PROBE void {Probe}{state.Symbol}({parameters}) {{ {uses}{Typedefs()}{ResultMarker} ankus_macro_result = {invocation}; (void)ankus_macro_result; }}",
                NativeMacroKind.Statement => $"static ANKUS_PROBE void {Probe}{state.Symbol}({parameters}) {{ {uses}{Typedefs()}{invocation}; }}",
                // A macro that returns returns from a version-1 function, whose result is a Datum, unless it returns another type.
                _ => $"static ANKUS_PROBE {ReturnType()} {Probe}{state.Symbol}({parameters}) {{ {uses}{Typedefs()}{invocation}; }}",
            };
        }

        internal string Parameters() => Parameters(probe: false);

        internal string Body()
        {
            string uses = Uses() + Typedefs();
            string invocation = Invocation();
            // A pointer to a type operand is a pointer to the wrapper's own array type, which only exists inside it.
            invocation = ResultType is null ? invocation : "(void *)(" + invocation + ")";
            return uses + (Shape.Kind == NativeMacroKind.Expression && state.Result != "void" ? $"return {invocation};" : invocation + ";");
        }

        /// <summary>
        /// Defines the node tag each node type operand pastes, as the wrapper's tag parameter.
        /// </summary>
        internal string Prelude() => string.Concat(Shape.Parameters.Where(static parameter => parameter.Operand == NativeMacroOperand.NodeType)
            .Select(static parameter => $"#define T_ankus_type_{parameter.Name} ankus_tag_{parameter.Name}\n"));

        internal IReadOnlyList<NativeMacroTypeOperand> TypeOperands() => [.. Shape.Parameters
            .Where(static parameter => parameter.Operand is NativeMacroOperand.Type or NativeMacroOperand.NodeType or NativeMacroOperand.Sized)
            .Select(parameter => new NativeMacroTypeOperand(parameter.Name, parameter.Operand == NativeMacroOperand.NodeType, parameter.Name == ResultType)
            {
                IsValue = parameter.Operand == NativeMacroOperand.Sized,
            })];

        // Each type operand is an array type of the size the caller passes, which sizeof measures and a cast points to.
        internal string Typedefs() => string.Concat(Shape.Parameters.Where(static parameter => parameter.Operand is NativeMacroOperand.Type or NativeMacroOperand.NodeType or NativeMacroOperand.Sized)
            .Select(static parameter => $"typedef char ankus_type_{parameter.Name}[ankus_size_{parameter.Name}]; (void)sizeof(ankus_type_{parameter.Name}); "));

        internal string Wrapper()
            => $"{state.Result} {NativeBindingHeaderHelpers.WrapperPrefix}{state.Symbol}({Parameters()}) {{ {Body()} }}";

        internal string ReturnType() => Return switch
        {
            ReturnMode.Datum => "Datum",
            ReturnMode.Void => "void",
            _ => ResultMarker,
        };


        internal string Parameters(bool probe)
        {
            if (Types.Count == 0)
            {
                return "void";
            }

            var parameters = new List<string>();
            for (int index = 0; index < Types.Count; index++)
            {
                NativeMacroParameter parameter = Shape.Parameters[index];
                if (parameter.Operand == NativeMacroOperand.Offset)
                {
                    parameters.Add("size_t " + Name(index));
                    continue;
                }

                if (parameter.Operand == NativeMacroOperand.Sized)
                {
                    parameters.Add("void *" + Name(index));
                    parameters.Add($"size_t ankus_size_{parameter.Name}");
                    continue;
                }

                if (parameter.Operand != NativeMacroOperand.Value)
                {
                    if (parameter.Operand == NativeMacroOperand.NodeType)
                    {
                        parameters.Add($"NodeTag ankus_tag_{parameter.Name}");
                    }

                    parameters.Add($"size_t ankus_size_{parameter.Name}");
                    continue;
                }

                string type = Types[index] ?? (probe ? "struct " + Hole + index.ToString(CultureInfo.InvariantCulture) +
                    new string('*', Depth[index]).Replace("*", " *", StringComparison.Ordinal) : "int");
                parameters.Add(Declare(parameter.IsPlace ? type + " *" : type, Name(index)));
            }

            return string.Join(", ", parameters);
        }

        // An operand the macro ignores, as a release build ignores an assertion's, is still used.
        internal string Uses() => string.Concat(Enumerable.Range(0, Types.Count).Select(index => Shape.Parameters[index].Operand switch
        {
            NativeMacroOperand.Value or NativeMacroOperand.Offset => "(void)" + Name(index) + "; ",
            NativeMacroOperand.Sized => $"(void){Name(index)}; (void)ankus_size_{Shape.Parameters[index].Name}; ",
            NativeMacroOperand.Type => $"(void)ankus_size_{Shape.Parameters[index].Name}; ",
            _ => $"(void)ankus_tag_{Shape.Parameters[index].Name}; (void)ankus_size_{Shape.Parameters[index].Name}; ",
        }));

        internal string Invocation()
        {
            if (Shape.Expansion is string expansion)
            {
                // The expansion names each formal by its placeholder, and each member offset by its own.
                var text = new StringBuilder();
                foreach (string token in expansion.Split(' '))
                {
                    int index = token.StartsWith(NativeBindingMacroExpansions.Formal, StringComparison.Ordinal)
                        ? int.Parse(token[NativeBindingMacroExpansions.Formal.Length..], NumberStyles.None, CultureInfo.InvariantCulture)
                        : token.StartsWith(NativeBindingMacroExpansions.Offset, StringComparison.Ordinal)
                            ? int.Parse(token[NativeBindingMacroExpansions.Offset.Length..], NumberStyles.None, CultureInfo.InvariantCulture)
                            : -1;
                    text.Append(index < 0 ? token : Shape.Parameters[index].IsPlace ? "(*" + Name(index) + ")" : Name(index)).Append(' ');
                }

                return Shape.Kind == NativeMacroKind.Expression ? "(" + text.ToString().TrimEnd() + ")" : text.ToString().TrimEnd();
            }

            var arguments = new List<string>();
            for (int index = 0; index < Shape.Parameters.Count; index++)
            {
                if (!Shape.Parameters[index].IsCapture)
                {
                    arguments.Add(Shape.Parameters[index].Operand switch
                    {
                        NativeMacroOperand.Type or NativeMacroOperand.NodeType => "ankus_type_" + Shape.Parameters[index].Name,
                        NativeMacroOperand.Sized => $"(*(ankus_type_{Shape.Parameters[index].Name} *){Name(index)})",
                        _ => Shape.Parameters[index].IsPlace ? "(*" + Name(index) + ")" : Name(index),
                    });
                }
            }

            return Shape.IsFunctionLike ? Shape.Name + "(" + string.Join(", ", arguments) + ")" : Shape.Name;
        }

        // A capture keeps the caller's name, which the macro reads; a formal is renamed, so it can't capture a name the
        // expansion uses.
        internal string Name(int index)
            => Shape.Parameters[index].Collides ? "ankus_arg_" + Shape.Parameters[index].Name : Shape.Parameters[index].Name;
    }
}

/// <summary>
/// The result a probe gives a macro that returns from its caller.
/// </summary>
internal enum ReturnMode
{
    /// <summary>
    /// A Datum, as a version-1 function returns.
    /// </summary>
    Datum,

    /// <summary>
    /// Nothing, for a bare return.
    /// </summary>
    Void,

    /// <summary>
    /// A placeholder, whose diagnostic names the type the macro returns.
    /// </summary>
    Marker,
}

/// <summary>
/// A C function that runs a function-like macro.
/// </summary>
/// <param name="Name">The function's symbol: the macro's name, with an overload's operand family.</param>
/// <param name="Result">The C result type.</param>
/// <param name="Parameters">The C parameter list: the formals, a pointer for each the macro assigns, then the identifiers it
/// reads from its caller.</param>
/// <param name="Body">The function's body.</param>
/// <param name="File">The header that defines the macro, relative to the include root.</param>
/// <param name="Macro">The macro's name, which every overload's C# method takes.</param>
internal sealed record NativeMacroWrapper(string Name, string Result, string Parameters, string Body, string File, string Macro)
{
    /// <summary>
    /// Gets the preprocessor definitions the function needs before it, which name a node type operand's tag.
    /// </summary>
    public string Prelude { get; init; } = string.Empty;

    /// <summary>
    /// Gets the operands that name a type, which C# passes as type arguments.
    /// </summary>
    public IReadOnlyList<NativeMacroTypeOperand> Types { get; init; } = [];
}

/// <summary>
/// An operand that names a type.
/// </summary>
/// <param name="Name">The formal.</param>
/// <param name="IsNode">Whether the macro pastes it into a node tag, so its type must be a tagged node.</param>
/// <param name="IsResult">Whether the macro returns a pointer to it.</param>
internal sealed record NativeMacroTypeOperand(string Name, bool IsNode, bool IsResult)
{
    /// <summary>
    /// Gets whether the operand is a value of the type, which the caller passes by address, rather than the type itself.
    /// </summary>
    public bool IsValue { get; init; }
}

/// <summary>
/// The macros that became functions, and why the others didn't.
/// </summary>
/// <param name="Wrappers">The functions, in name order.</param>
/// <param name="Skips">Each other macro's reason.</param>
internal sealed record NativeMacroInference(IReadOnlyList<NativeMacroWrapper> Wrappers, IReadOnlyDictionary<string, string> Skips);

using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Ankus.Build;

/// <summary>
/// Expands each PostgreSQL macro with its formals as placeholder names, through the compiler's own preprocessor, so the
/// expansion shows everything the macro does after the macros it uses expand too: the members it reads from an operand,
/// the casts an operand goes through, and the identifiers it reads from its caller.
/// </summary>
internal static partial class NativeBindingMacroExpansions
{
    /// <summary>
    /// Begins the placeholder name of each formal in an expansion.
    /// </summary>
    internal const string Formal = "ankus_formal_";

    /// <summary>
    /// Begins the placeholder of each member offset in an expansion that a wrapper runs.
    /// </summary>
    internal const string Offset = "ankus_offset_";

    /// <summary>
    /// Begins the placeholder of each sizeof of a type operand, which the wrapper replaces with the size its caller passes.
    /// </summary>
    internal const string Measure = "ankus_measure_";

    /// <summary>
    /// Begins the placeholder of each node tag pasted from a node type operand, which the wrapper takes as a parameter.
    /// </summary>
    internal const string NodeTag = "ankus_nodetag_";

    /// <summary>
    /// Begins the placeholder of each address taken of a measured value, which the caller passes as a pointer.
    /// </summary>
    internal const string Address = "ankus_address_";

    // Each invocation sits on this line of this file, so __FILE__ and __LINE__ in a macro expand to these whatever the
    // scratch directory is, and the expansion keeps the names in their place.
    private const string Location = "ankus_expansion_location";
    private const string LocationLine = "2147483000";

    private const string Begin = "ankus_expansion_begin_";
    private const string End = "ankus_expansion_end_";

    private static readonly string[] s_punctuators =
    [
        "...", "<<=", ">>=", "->", "++", "--", "<<", ">>", "<=", ">=", "==", "!=", "&&", "||", "*=", "/=", "%=", "+=", "-=", "&=",
        "^=", "|=", "##",
    ];

    private static readonly HashSet<string> s_keywords = new(StringComparer.Ordinal)
    {
        "auto", "break", "case", "char", "const", "continue", "default", "do", "double", "else", "enum", "extern", "float", "for",
        "goto", "if", "inline", "int", "long", "register", "restrict", "return", "short", "signed", "sizeof", "static", "struct",
        "switch", "typedef", "union", "unsigned", "void", "volatile", "while", "_Alignas", "_Alignof", "_Atomic", "_Bool",
        "_Complex", "_Generic", "_Imaginary", "_Noreturn", "_Static_assert", "_Thread_local", "__typeof__", "typeof",
        "__attribute__", "__extension__", "__inline", "__inline__", "__restrict", "__asm__", "asm", "__volatile__", "__const",
        "__signed__", "__alignof__", "__builtin_offsetof", "__builtin_va_arg", "__builtin_types_compatible_p", "__auto_type",
        "__int128", "alignof", "bool", "true", "false", "nullptr", "static_assert", "thread_local", "constexpr",
    };

    /// <summary>
    /// Expands the final definition of each macro the headers under the include root define.
    /// </summary>
    /// <param name="compiler">The Clang frontend.</param>
    /// <param name="options">The frontend's language, include and target options.</param>
    /// <param name="source">The header manifest's source file.</param>
    /// <param name="includeRoot">The server include directory.</param>
    /// <param name="directory">A scratch directory.</param>
    /// <param name="cancellationToken">Cancels the preprocessor.</param>
    /// <returns>Each macro's expansion, in name order.</returns>
    internal static async Task<IReadOnlyList<NativeMacroExpansion>> ExpandAsync(string compiler, IReadOnlyList<string> options, string source,
        string includeRoot, string directory, CancellationToken cancellationToken)
    {
        List<string> preprocessing = [.. options.Where(static option => option is not ("-fsyntax-only" or "/Zs"))];
        string[] definitions = OperatingSystem.IsWindows() ? ["/clang:-E", "/clang:-dD"] : ["-E", "-dD"];
        string defined = Path.Join(directory, "macro-definitions.i");
        await NativeBindingHeaderCommand.CompileAsync(compiler, [.. preprocessing, .. definitions, source], defined, directory,
            cancellationToken, inspectBodies: true);
        string root = includeRoot.Replace('\\', '/');
        root = root.EndsWith('/') ? root : root + "/";
        Dictionary<string, (string File, IReadOnlyList<string>? Formals)> macros = Definitions(File.ReadLines(defined), root);

        StringBuilder invocations = new StringBuilder(await File.ReadAllTextAsync(source, cancellationToken)).AppendLine();
        var names = new List<string>();
        foreach ((string name, (string _, IReadOnlyList<string>? formals)) in macros.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
        {
            if (formals is not null && formals.Contains("..."))
            {
                continue;
            }

            string index = names.Count.ToString(CultureInfo.InvariantCulture);
            names.Add(name);
            invocations.Append("#line ").Append(LocationLine).Append(" \"").Append(Location).AppendLine("\"");
            invocations.Append(Begin).Append(index).Append(' ').Append(name);
            if (formals is not null)
            {
                invocations.Append('(').AppendJoin(", ", formals.Select((_, position) => Formal + position.ToString(CultureInfo.InvariantCulture)))
                    .Append(')');
            }

            invocations.Append(' ').Append(End).Append(index).AppendLine();
        }

        string input = Path.Join(directory, "macro-expansions.c");
        string expanded = Path.Join(directory, "macro-expansions.i");
        await File.WriteAllTextAsync(input, invocations.ToString(), cancellationToken);
        string[] expand = OperatingSystem.IsWindows() ? ["/clang:-E", "/clang:-P"] : ["-E", "-P"];
        await NativeBindingHeaderCommand.CompileAsync(compiler, [.. preprocessing, .. expand, input], expanded, directory, cancellationToken,
            inspectBodies: true);
        string text = await File.ReadAllTextAsync(expanded, cancellationToken);
        var result = new List<NativeMacroExpansion>();
        int searchFrom = 0;
        for (int index = 0; index < names.Count; index++)
        {
            // Each marker is a whole token, so a later index that begins with this one's digits doesn't match.
            string begin = Begin + index.ToString(CultureInfo.InvariantCulture);
            string end = End + index.ToString(CultureInfo.InvariantCulture);
            int start = Marker(text, begin, searchFrom);
            int stop = start < 0 ? -1 : Marker(text, end, start + begin.Length);
            if (start < 0 || stop < 0)
            {
                continue;
            }

            searchFrom = stop;
            (string file, IReadOnlyList<string>? formals) = macros[names[index]];
            // A wrapper that runs the expansion reports its own location, as one that calls the macro does.
            result.Add(new NativeMacroExpansion(names[index], file, formals, [.. Tokenize(text[(start + begin.Length)..stop])
                .Select(static token => token.Text switch
                {
                    "\"" + Location + "\"" => new NativeMacroToken(NativeCTokenKind.Identifier, "__FILE__"),
                    LocationLine => new NativeMacroToken(NativeCTokenKind.Identifier, "__LINE__"),
                    _ => token,
                })]));
        }

        return result;
    }

    /// <summary>
    /// Reads the final definition of each macro from the preprocessor's definition dump, with the header that defines it.
    /// </summary>
    /// <param name="lines">The dump, with line markers.</param>
    /// <param name="root">The include root, ending in a slash.</param>
    /// <returns>Each macro under the root, with its formals if it is function-like.</returns>
    internal static Dictionary<string, (string File, IReadOnlyList<string>? Formals)> Definitions(IEnumerable<string> lines, string root)
    {
        var macros = new Dictionary<string, (string File, IReadOnlyList<string>? Formals)>(StringComparer.Ordinal);
        string? file = null;
        foreach (string line in lines)
        {
            if (LineMarker().Match(line) is { Success: true } marker)
            {
                file = marker.Groups["file"].Value.Replace("\\\\", "/", StringComparison.Ordinal).Replace('\\', '/');
                continue;
            }

            if (Undefinition().Match(line) is { Success: true } undefinition)
            {
                macros.Remove(undefinition.Groups["name"].Value);
                continue;
            }

            if (Definition().Match(line) is not { Success: true } definition)
            {
                continue;
            }

            string name = definition.Groups["name"].Value;
            // Windows and macOS file systems ignore case, so a line marker can spell the include root differently.
            if (file is null || !file.StartsWith(root, OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase))
            {
                macros.Remove(name);
                continue;
            }

            IReadOnlyList<string>? formals = definition.Groups["parameters"].Success
                ? [.. definition.Groups["parameters"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)]
                : null;
            macros[name] = (file[root.Length..], formals);
        }

        return macros;
    }

    /// <summary>
    /// Splits preprocessed C into tokens.
    /// </summary>
    /// <param name="text">The C text.</param>
    /// <returns>The tokens.</returns>
    internal static IReadOnlyList<NativeMacroToken> Tokenize(string text)
    {
        var tokens = new List<NativeMacroToken>();
        int position = 0;
        while (position < text.Length)
        {
            char character = text[position];
            if (char.IsWhiteSpace(character))
            {
                position++;
                continue;
            }

            int start = position;
            if (character is '"' or '\'' || (character is 'L' or 'u' or 'U') && position + 1 < text.Length && Quoted(text, position))
            {
                while (text[position] is not ('"' or '\''))
                {
                    position++;
                }

                char quote = text[position++];
                while (position < text.Length && text[position] != quote)
                {
                    position += text[position] == '\\' ? 2 : 1;
                }

                position++;
                tokens.Add(new NativeMacroToken(NativeCTokenKind.Literal, text[start..Math.Min(position, text.Length)]));
            }
            else if (char.IsLetter(character) || character == '_')
            {
                while (position < text.Length && (char.IsLetterOrDigit(text[position]) || text[position] == '_'))
                {
                    position++;
                }

                string word = text[start..position];
                tokens.Add(new NativeMacroToken(s_keywords.Contains(word) ? NativeCTokenKind.Keyword : NativeCTokenKind.Identifier, word));
            }
            else if (char.IsDigit(character) || character == '.' && position + 1 < text.Length && char.IsDigit(text[position + 1]))
            {
                position++;
                while (position < text.Length && (char.IsLetterOrDigit(text[position]) || text[position] is '_' or '.' ||
                    text[position] is '+' or '-' && text[position - 1] is 'e' or 'E' or 'p' or 'P'))
                {
                    position++;
                }

                tokens.Add(new NativeMacroToken(NativeCTokenKind.Literal, text[start..position]));
            }
            else
            {
                string punctuator = s_punctuators.FirstOrDefault(candidate => string.CompareOrdinal(text, position, candidate, 0, candidate.Length) == 0)
                    ?? character.ToString();
                position += punctuator.Length;
                tokens.Add(new NativeMacroToken(NativeCTokenKind.Punctuation, punctuator));
            }
        }

        return tokens;
    }

    private static int Marker(string text, string marker, int from)
    {
        for (int at = text.IndexOf(marker, from, StringComparison.Ordinal); at >= 0; at = text.IndexOf(marker, at + 1, StringComparison.Ordinal))
        {
            int after = at + marker.Length;
            if (after == text.Length || !(char.IsLetterOrDigit(text[after]) || text[after] == '_'))
            {
                return at;
            }
        }

        return -1;
    }

    // A string or character literal with an encoding prefix such as L, u8, u or U.
    private static bool Quoted(string text, int position)
    {
        int next = position + 1;
        if (text[position] == 'u' && next < text.Length && text[next] == '8')
        {
            next++;
        }

        return next < text.Length && text[next] is '"' or '\'' && (position == 0 || !(char.IsLetterOrDigit(text[position - 1]) || text[position - 1] == '_'));
    }

    [GeneratedRegex(@"^#\s*(?:line\s+)?\d+\s+""(?<file>(?:[^""\\]|\\.)*)""")]
    private static partial Regex LineMarker();

    [GeneratedRegex(@"^#\s*define\s+(?<name>[A-Za-z_]\w*)(?:\((?<parameters>[^)]*)\))?")]
    private static partial Regex Definition();

    [GeneratedRegex(@"^#\s*undef\s+(?<name>[A-Za-z_]\w*)")]
    private static partial Regex Undefinition();
}

/// <summary>
/// A token of preprocessed C.
/// </summary>
/// <param name="Kind">The token's kind.</param>
/// <param name="Text">Its spelling.</param>
internal sealed record NativeMacroToken(NativeCTokenKind Kind, string Text);

/// <summary>
/// A macro and what it expands to.
/// </summary>
/// <param name="Name">The macro's name.</param>
/// <param name="File">The header that defines it, relative to the include root.</param>
/// <param name="Formals">Its formals, or null for an object-like macro.</param>
/// <param name="Tokens">Its expansion, with each formal spelled as a placeholder name.</param>
internal sealed record NativeMacroExpansion(string Name, string File, IReadOnlyList<string>? Formals, IReadOnlyList<NativeMacroToken> Tokens);

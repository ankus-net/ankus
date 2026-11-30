using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Ankus.Build;

/// <summary>
/// Compares the assert-enabled and release flavors of a PostgreSQL installation's headers, as pgrx 0.20.1 does, so that
/// both flavors of one version bind the same items. The compiler reads the headers a second time as the other flavor:
/// with <c>USE_ASSERT_CHECKING</c> defined on the command line, or with its definitions blanked.
/// </summary>
internal static partial class NativeBindingFlavors
{
    /// <summary>
    /// Names the macro whose definition selects PostgreSQL's assertion-enabled declarations.
    /// </summary>
    internal const string AssertChecking = "USE_ASSERT_CHECKING";

    /// <summary>
    /// Finds the names the bindings leave out: those the inspected flavor declares and the other doesn't, functions the
    /// flavors declare with different prototypes, and in an assert-enabled build the functions a release build defines
    /// as macros.
    /// </summary>
    /// <param name="compiler">The Clang frontend.</param>
    /// <param name="options">The frontend's language, include and target options, including syntax-only compilation.</param>
    /// <param name="source">The header manifest's source file.</param>
    /// <param name="ast">The serialized AST of the inspected flavor, with its detailed preprocessing record.</param>
    /// <param name="library">The libclang module matching the compiler.</param>
    /// <param name="directory">A scratch directory.</param>
    /// <param name="cancellationToken">Cancels the frontend and workers.</param>
    /// <returns>The flavor-specific names, in ordinal order.</returns>
    internal static async Task<IReadOnlyList<string>> SpecificAsync(string compiler, IReadOnlyList<string> options, string source,
        string ast, string library, string directory, CancellationToken cancellationToken)
        => (await NamesAsync(compiler, options, source, ast, library, directory, cancellationToken)).Specific;

    /// <summary>
    /// Compares both flavors, as <see cref="SpecificAsync"/> does, and also names the functions that this flavor declares
    /// where the other defines a function-like macro, such as an assertion helper only an assert-enabled build declares.
    /// </summary>
    /// <param name="compiler">The Clang frontend.</param>
    /// <param name="options">The frontend's options.</param>
    /// <param name="source">The header manifest's source file.</param>
    /// <param name="ast">The inspected flavor's serialized AST.</param>
    /// <param name="library">The libclang module.</param>
    /// <param name="directory">A scratch directory.</param>
    /// <param name="cancellationToken">Cancels the frontend and workers.</param>
    /// <returns>The flavor-specific names, and the functions the other flavor defines as macros.</returns>
    internal static async Task<NativeFlavorNames> NamesAsync(string compiler, IReadOnlyList<string> options, string source,
        string ast, string library, string directory, CancellationToken cancellationToken)
    {
        string[] preprocess = OperatingSystem.IsWindows() ? ["/clang:-E", "/clang:-dM"] : ["-E", "-dM"];
        List<string> preprocessing = [.. options.Where(static option => option is not ("-fsyntax-only" or "/Zs")), .. preprocess];
        Dictionary<string, bool> ownMacros = await MacrosAsync(compiler, [.. preprocessing, source], Path.Join(directory, "flavor-own.h"),
            directory, cancellationToken);
        NativeFlavorDeclarations own = await DeclarationsAsync(ast, library, "own", directory, cancellationToken);
        bool assertEnabled = ownMacros.ContainsKey(AssertChecking);
        // The other flavor drops any command-line definition, then blanks the headers' own or defines the macro.
        List<string> other = assertEnabled ? await BlankAsync(own.AssertDefinitions, directory, cancellationToken) : ["-D" + AssertChecking + "=1"];
        List<string> otherOptions = WithoutAssertChecking(options);
        List<string> otherPreprocessing = WithoutAssertChecking(preprocessing);

        string otherAst = Path.Join(directory, "flavor-other.ast");
        await NativeBindingHeaderCommand.CompileAsync(compiler,
            [.. otherOptions, .. other, "-Xclang", "-emit-pch", "-Xclang", "-o", "-Xclang", otherAst, source],
            Path.Join(directory, "flavor-other.txt"), directory, cancellationToken);
        Dictionary<string, bool> otherMacros = await MacrosAsync(compiler, [.. otherPreprocessing, .. other, source],
            Path.Join(directory, "flavor-other.h"), directory, cancellationToken);
        NativeFlavorDeclarations counterpart = await DeclarationsAsync(otherAst, library, "other", directory, cancellationToken);
        return new NativeFlavorNames(Specific(ownMacros, own, otherMacros, counterpart, assertEnabled), Calls(ownMacros, own, otherMacros))
        {
            AssertEnabled = assertEnabled,
            OtherOptions = [.. otherOptions, .. other],
            OtherCalls = counterpart.Functions.Where(pair => !own.Functions.ContainsKey(pair.Key) &&
                ownMacros.TryGetValue(pair.Key, out bool functionLike) && functionLike).ToDictionary(StringComparer.Ordinal),
        };
    }

    /// <summary>
    /// Names the functions this flavor declares where the other flavor defines a function-like macro, which a generated
    /// macro function calls so both flavors have it.
    /// </summary>
    /// <param name="ownMacros">The inspected flavor's macros.</param>
    /// <param name="own">The inspected flavor's declarations.</param>
    /// <param name="otherMacros">The other flavor's macros.</param>
    /// <returns>The functions, in ordinal order.</returns>
    internal static IReadOnlyList<string> Calls(IReadOnlyDictionary<string, bool> ownMacros, NativeFlavorDeclarations own,
        IReadOnlyDictionary<string, bool> otherMacros)
        => [.. own.Functions.Keys.Where(name => !ownMacros.ContainsKey(name) && otherMacros.TryGetValue(name, out bool functionLike) && functionLike)
            .Order(StringComparer.Ordinal)];

    /// <summary>
    /// Decides the flavor-specific names from both flavors' active macros and declarations.
    /// </summary>
    /// <param name="ownMacros">The inspected flavor's macros still defined after its headers, and whether each is function-like.</param>
    /// <param name="own">The inspected flavor's declarations.</param>
    /// <param name="otherMacros">The other flavor's macros.</param>
    /// <param name="other">The other flavor's declarations.</param>
    /// <param name="assertEnabled">Whether the inspected flavor enables assertions.</param>
    /// <returns>The flavor-specific names, in ordinal order.</returns>
    internal static IReadOnlyList<string> Specific(IReadOnlyDictionary<string, bool> ownMacros, NativeFlavorDeclarations own,
        IReadOnlyDictionary<string, bool> otherMacros, NativeFlavorDeclarations other, bool assertEnabled)
    {
        var otherNames = new HashSet<string>(other.Names, StringComparer.Ordinal);
        bool Declares(string name) => otherMacros.ContainsKey(name) || other.Functions.ContainsKey(name) || otherNames.Contains(name);

        var specific = new SortedSet<string>(StringComparer.Ordinal);
        foreach (string name in ownMacros.Keys.Concat(own.Functions.Keys).Concat(own.Names).Where(name => !Declares(name)))
        {
            _ = specific.Add(name);
        }

        foreach ((string name, string prototype) in own.Functions)
        {
            if (ownMacros.ContainsKey(name))
            {
                continue;
            }

            // One name with two prototypes has no binding that serves both flavors.
            if (!otherMacros.ContainsKey(name) && other.Functions.TryGetValue(name, out string? counterpart) && counterpart != prototype)
            {
                _ = specific.Add(name);
            }

            // A function that an assert-enabled build declares where a release build defines a macro has no release binding.
            if (assertEnabled && otherMacros.TryGetValue(name, out bool functionLike) && functionLike)
            {
                _ = specific.Add(name);
            }
        }

        return [.. specific];
    }

    /// <summary>
    /// Lists the macros still defined after the headers, as the compiler's macro dump prints them.
    /// </summary>
    private static async Task<Dictionary<string, bool>> MacrosAsync(string compiler, IReadOnlyList<string> arguments, string output,
        string directory, CancellationToken cancellationToken)
    {
        await NativeBindingHeaderCommand.CompileAsync(compiler, arguments, output, directory, cancellationToken, inspectBodies: true);
        var macros = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (Match match in File.ReadLines(output).Select(static line => MacroDefinition().Match(line)).Where(static match => match.Success))
        {
            macros[match.Groups["name"].Value] = match.Groups["parameters"].Success;
        }

        return macros;
    }

    /// <summary>
    /// Maps each file that defines <c>USE_ASSERT_CHECKING</c> to a copy with those definitions blanked, keeping every
    /// other line where it was, through a compiler overlay.
    /// </summary>
    private static async Task<List<string>> BlankAsync(IReadOnlyList<NativeFlavorLocation> definitions, string directory,
        CancellationToken cancellationToken)
    {
        // A definition on the command line has no file, and the other flavor's arguments already leave it out.
        definitions = [.. definitions.Where(static location => File.Exists(location.File))];
        if (definitions.Count == 0)
        {
            return [];
        }

        var roots = new List<Dictionary<string, string>>();
        int index = 0;
        foreach (IGrouping<string, NativeFlavorLocation> file in definitions.GroupBy(static location => location.File, StringComparer.Ordinal))
        {
            string[] lines = await File.ReadAllLinesAsync(file.Key, cancellationToken);
            foreach (NativeFlavorLocation location in file)
            {
                // A definition continues while its line ends in a backslash.
                for (int line = location.Line - 1; line >= 0 && line < lines.Length; line++)
                {
                    bool continued = lines[line].TrimEnd().EndsWith('\\');
                    lines[line] = string.Empty;
                    if (!continued)
                    {
                        break;
                    }
                }
            }

            string replacement = Path.Join(directory, "flavor-" + (index++).ToString(CultureInfo.InvariantCulture) + "-" + Path.GetFileName(file.Key));
            await File.WriteAllLinesAsync(replacement, lines, cancellationToken);
            roots.Add(new(StringComparer.Ordinal)
            {
                ["type"] = "file",
                ["name"] = Path.GetFullPath(file.Key),
                ["external-contents"] = Path.GetFullPath(replacement),
            });
        }

        string overlay = Path.Join(directory, "flavor-overlay.json");
        await File.WriteAllTextAsync(overlay, JsonSerializer.Serialize(new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["version"] = 0,
            ["case-sensitive"] = OperatingSystem.IsWindows() ? "false" : "true",
            ["roots"] = roots,
        }), cancellationToken);
        return ["-Xclang", "-ivfsoverlay", "-Xclang", overlay];
    }

    /// <summary>
    /// Removes the command-line definitions of <c>USE_ASSERT_CHECKING</c>, as pgrx's <c>without_assert_checking</c> does.
    /// </summary>
    /// <param name="arguments">The compiler arguments.</param>
    /// <returns>The arguments without those definitions.</returns>
    internal static List<string> WithoutAssertChecking(IReadOnlyList<string> arguments)
    {
        static bool Defines(string value) => value == AssertChecking || value.StartsWith(AssertChecking + "=", StringComparison.Ordinal);

        var result = new List<string>(arguments.Count);
        for (int index = 0; index < arguments.Count; index++)
        {
            string argument = arguments[index];
            if (argument is "-D" or "/D")
            {
                if (index + 1 < arguments.Count && Defines(arguments[index + 1]))
                {
                    index++;
                    continue;
                }

                result.Add(argument);
            }
            else if (!((argument.StartsWith("-D", StringComparison.Ordinal) || argument.StartsWith("/D", StringComparison.Ordinal)) &&
                Defines(argument[2..])))
            {
                result.Add(argument);
            }
        }

        return result;
    }

    private static async Task<NativeFlavorDeclarations> DeclarationsAsync(string ast, string library, string name, string directory,
        CancellationToken cancellationToken)
    {
        string input = Path.Join(directory, "flavor-" + name + "-request.json");
        string output = Path.Join(directory, "flavor-" + name + ".json");
        await File.WriteAllTextAsync(input, JsonSerializer.Serialize(new NativeFlavorRequest(ast, Path.GetFullPath(library)),
            NativeBindingRecordWorker.JsonOptions), cancellationToken);
        await NativeBindingRecordWorker.RunProcessAsync("binding-flavor-worker", "Native flavor worker", input, output, directory,
            cancellationToken);
        await using FileStream result = File.OpenRead(output);
        return await JsonSerializer.DeserializeAsync<NativeFlavorDeclarations>(result, NativeBindingRecordWorker.JsonOptions, cancellationToken)
            ?? throw new FormatException("Missing native flavor result.");
    }

    /// <summary>
    /// Runs once in a dedicated process and writes a serialized AST's file-scope declarations to standard output.
    /// </summary>
    /// <param name="arguments">The request file.</param>
    internal static async Task RunAsync(string[] arguments)
    {
        if (arguments.Length != 1)
        {
            throw new ArgumentException("Expected binding-flavor-worker <request-json>.", nameof(arguments));
        }

        NativeFlavorRequest request;
        await using (FileStream stream = File.OpenRead(arguments[0]))
        {
            request = await JsonSerializer.DeserializeAsync<NativeFlavorRequest>(stream, NativeBindingRecordWorker.JsonOptions)
                ?? throw new FormatException("Empty native flavor request.");
        }

        NativeFlavorDeclarations declarations = Read(request);
        await using Stream output = Console.OpenStandardOutput();
        await JsonSerializer.SerializeAsync(output, declarations, NativeBindingRecordWorker.JsonOptions);
    }

    /// <summary>
    /// Reads a serialized AST's file-scope declarations and where it defines <c>USE_ASSERT_CHECKING</c>.
    /// </summary>
    private static unsafe NativeFlavorDeclarations Read(NativeFlavorRequest request)
    {
        using var library = new NativeClang(request.Library);
        using NativeClangUnit unit = library.Load(request.Ast);
        var functions = new SortedDictionary<string, string>(StringComparer.Ordinal);
        var names = new SortedSet<string>(StringComparer.Ordinal);
        var definitions = new List<NativeFlavorLocation>();
        NativeClangCursor root = ((delegate* unmanaged[Cdecl]<nint, NativeClangCursor>)library.Export("clang_getTranslationUnitCursor"))(
            unit.DangerousGetHandle());
        library.LoadDeclarations(root);
        foreach (NativeClangCursor cursor in library.Children(root, limit: 10_000_000))
        {
            string name = library.Name(cursor);
            switch (cursor.Kind)
            {
                // CXCursor_FunctionDecl.
                case 8:
                    _ = functions.TryAdd(name, library.Spelling(library.Type(cursor)));
                    break;

                // CXCursor_VarDecl, CXCursor_TypedefDecl, CXCursor_StructDecl and CXCursor_UnionDecl.
                case 9 or 20 or 2 or 3:
                    AddIdentifier(names, name);
                    break;

                // CXCursor_EnumDecl, whose CXCursor_EnumConstantDecl members are names too.
                case 5:
                    AddIdentifier(names, name);
                    foreach (NativeClangCursor member in library.Children(cursor).Where(static member => member.Kind == 7))
                    {
                        AddIdentifier(names, library.Name(member));
                    }

                    break;

                // CXCursor_MacroDefinition.
                case 501 when name == AssertChecking:
                    NativeClangLocation location = ((delegate* unmanaged[Cdecl]<NativeClangCursor, NativeClangLocation>)library.Export(
                        "clang_getCursorLocation"))(cursor);
                    nint file = 0;
                    uint line;
                    uint column;
                    uint offset;
                    ((delegate* unmanaged[Cdecl]<NativeClangLocation, nint*, uint*, uint*, uint*, void>)library.Export("clang_getFileLocation"))(
                        location, &file, &line, &column, &offset);
                    if (file != 0)
                    {
                        definitions.Add(new NativeFlavorLocation(
                            library.Text(((delegate* unmanaged[Cdecl]<nint, NativeClangString>)library.Export("clang_getFileName"))(file)),
                            (int)line));
                    }

                    break;
            }
        }

        return new NativeFlavorDeclarations(functions, [.. names], definitions);
    }

    private static void AddIdentifier(SortedSet<string> names, string name)
    {
        if (Identifier().IsMatch(name))
        {
            _ = names.Add(name);
        }
    }

    [GeneratedRegex(@"\A#define (?<name>[A-Za-z_][A-Za-z0-9_]*)(?<parameters>\()?")]
    private static partial Regex MacroDefinition();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex Identifier();
}

/// <summary>
/// Names a serialized AST and the libclang module that reads it.
/// </summary>
/// <param name="Ast">The serialized AST.</param>
/// <param name="Library">The libclang module.</param>
internal sealed record NativeFlavorRequest(string Ast, string Library);

/// <summary>
/// Holds one build flavor's file-scope declarations.
/// </summary>
/// <param name="Functions">Each function's prototype, from its name.</param>
/// <param name="Names">The variables, typedefs, record and enum tags, and enum constants.</param>
/// <param name="AssertDefinitions">Where the headers define <c>USE_ASSERT_CHECKING</c>.</param>
internal sealed record NativeFlavorDeclarations(IReadOnlyDictionary<string, string> Functions, IReadOnlyList<string> Names,
    IReadOnlyList<NativeFlavorLocation> AssertDefinitions);

/// <summary>
/// Locates a macro definition.
/// </summary>
/// <param name="File">The file.</param>
/// <param name="Line">The one-based line.</param>
internal sealed record NativeFlavorLocation(string File, int Line);

/// <summary>
/// The names that differ between an assert-enabled and a release build.
/// </summary>
/// <param name="Specific">The names only this flavor declares, which neither flavor binds.</param>
/// <param name="Calls">The functions this flavor declares where the other defines a function-like macro.</param>
internal sealed record NativeFlavorNames(IReadOnlyList<string> Specific, IReadOnlyList<string> Calls)
{
    /// <summary>
    /// Gets whether the inspected build enables assertions.
    /// </summary>
    public bool AssertEnabled { get; init; }

    /// <summary>
    /// Gets the frontend options that read the headers as the other flavor, or none.
    /// </summary>
    public IReadOnlyList<string> OtherOptions { get; init; } = [];

    /// <summary>
    /// Gets the prototype of each function the other flavor declares where this one defines a function-like macro.
    /// </summary>
    public IReadOnlyDictionary<string, string> OtherCalls { get; init; } = new Dictionary<string, string>();
}

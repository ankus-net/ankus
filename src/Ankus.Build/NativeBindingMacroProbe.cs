using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Ankus.Build;

/// <summary>
/// Has the compiler evaluate the PostgreSQL object-like macros that the cexpr port can't, such as one naming an enum
/// constant, as pgrx 0.20's integer constant probe does. Each becomes a constant declaration whose type and value Clang
/// establishes, and a macro that isn't an integer expression is left out.
/// </summary>
internal static class NativeBindingMacroProbe
{
    /// <summary>
    /// Begins the name of each probe declaration.
    /// </summary>
    private const string Prefix = "ankus_macro_probe_";

    /// <summary>
    /// Appends a constant declaration for each macro to the header manifest.
    /// </summary>
    /// <param name="headers">The header manifest's source.</param>
    /// <param name="names">The macros to evaluate.</param>
    /// <returns>The probe's source.</returns>
    internal static string Source(string headers, IEnumerable<string> names) => Source(headers, names, out _);

    /// <summary>
    /// Appends a constant declaration for each macro and records the line each declaration is on.
    /// </summary>
    /// <param name="headers">The header manifest's source.</param>
    /// <param name="names">The macros to evaluate.</param>
    /// <param name="lines">Each declaration's one-based line.</param>
    /// <returns>The probe's source.</returns>
    internal static string Source(string headers, IEnumerable<string> names, out Dictionary<int, string> lines)
    {
        var source = new StringBuilder(headers);
        source.AppendLine();
        lines = [];
        int line = source.ToString().Count(static character => character == '\n') + 1;
        foreach (string name in names)
        {
            source.Append("#ifdef ").AppendLine(name)
                .Append("static const __typeof__((").Append(name).Append(")) ").Append(Prefix).Append(name)
                .Append(" = (").Append(name).AppendLine(");")
                .AppendLine("#endif");
            lines[line + 1] = name;
            line += 3;
        }

        return source.ToString();
    }

    /// <summary>
    /// Evaluates the macros through Clang and returns the integer ones as constants.
    /// </summary>
    /// <param name="compiler">The Clang frontend.</param>
    /// <param name="options">The frontend's language, include and target options, including syntax-only compilation.</param>
    /// <param name="headers">The header manifest's source.</param>
    /// <param name="names">The macros to evaluate.</param>
    /// <param name="library">The libclang module matching the compiler.</param>
    /// <param name="directory">A scratch directory.</param>
    /// <param name="cancellationToken">Cancels the frontend and worker.</param>
    /// <returns>Each integer macro's constant, typed by its width and sign.</returns>
    internal static async Task<IReadOnlyDictionary<string, NativeBindingConstant>> EvaluateAsync(string compiler, IReadOnlyList<string> options,
        string headers, IReadOnlyList<string> names, string library, string directory, CancellationToken cancellationToken)
    {
        string source = Path.Join(directory, "macro-probe.c");
        string ast = Path.Join(directory, "macro-probe.ast");
        await File.WriteAllTextAsync(source, Source(headers, names, out Dictionary<int, string> lines), cancellationToken);
        // A macro that isn't an expression makes only its own declaration invalid, and the compiler reports it on that line.
        string errors = await NativeBindingHeaderCommand.CompileAsync(compiler,
            [.. options, "-Xclang", "-ferror-limit", "-Xclang", "0", "-Xclang", "-fallow-pch-with-compiler-errors", "-Xclang", "-emit-pch", "-Xclang", "-o", "-Xclang", ast, source],
            Path.Join(directory, "macro-probe.txt"), directory, cancellationToken, allowErrors: true);
        if (!File.Exists(ast))
        {
            throw new InvalidOperationException("The macro probe produced no AST: " + errors);
        }

        var rejected = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in errors.Split('\n'))
        {
            int marker = line.IndexOf("macro-probe.c", StringComparison.Ordinal);
            if (marker < 0 || !line.Contains("error", StringComparison.Ordinal))
            {
                continue;
            }

            string[] parts = line[(marker + "macro-probe.c".Length)..].Split([':', '('], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length > 0 && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int number) &&
                lines.TryGetValue(number, out string? name))
            {
                rejected.Add(name);
            }
        }

        names = [.. names.Where(name => !rejected.Contains(name))];
        string input = Path.Join(directory, "macro-probe-request.json");
        string output = Path.Join(directory, "macro-probe.json");
        await File.WriteAllTextAsync(input, JsonSerializer.Serialize(new NativeMacroProbeRequest(ast, Path.GetFullPath(library), names),
            NativeBindingRecordWorker.JsonOptions), cancellationToken);
        await NativeBindingRecordWorker.RunProcessAsync("binding-macro-worker", "Native macro probe worker", input, output, directory,
            cancellationToken);
        await using FileStream result = File.OpenRead(output);
        return await JsonSerializer.DeserializeAsync<Dictionary<string, NativeBindingConstant>>(result, cancellationToken: cancellationToken)
            ?? throw new FormatException("Missing native macro probe result.");
    }

    /// <summary>
    /// Runs once in a dedicated process and writes the evaluated constants to standard output.
    /// </summary>
    /// <param name="arguments">The request file.</param>
    internal static async Task RunAsync(string[] arguments)
    {
        if (arguments.Length != 1)
        {
            throw new ArgumentException("Expected binding-macro-worker <request-json>.", nameof(arguments));
        }

        NativeMacroProbeRequest request;
        await using (FileStream stream = File.OpenRead(arguments[0]))
        {
            request = await JsonSerializer.DeserializeAsync<NativeMacroProbeRequest>(stream, NativeBindingRecordWorker.JsonOptions)
                ?? throw new FormatException("Empty native macro probe request.");
        }

        using var library = new NativeClang(request.Library);
        using NativeClangUnit unit = library.Load(request.Ast);
        var wanted = new HashSet<string>(request.Names, StringComparer.Ordinal);
        var constants = new SortedDictionary<string, NativeBindingConstant>(StringComparer.Ordinal);
        unsafe
        {
            NativeClangCursor root = ((delegate* unmanaged[Cdecl]<nint, NativeClangCursor>)library.Export("clang_getTranslationUnitCursor"))(
                unit.DangerousGetHandle());
            foreach (NativeClangCursor cursor in library.Children(root, limit: 10_000_000))
            {
                // CXCursor_VarDecl.
                string spelling = cursor.Kind == 9 ? library.Name(cursor) : string.Empty;
                if (!spelling.StartsWith(Prefix, StringComparison.Ordinal) || !wanted.Contains(spelling[Prefix.Length..]) ||
                    ((delegate* unmanaged[Cdecl]<NativeClangCursor, uint>)library.Export("clang_isInvalidDeclaration"))(cursor) != 0 ||
                    !library.TryEvaluateInteger(cursor, out long value, out bool unsigned))
                {
                    continue;
                }

                NativeClangType type = library.Transform(library.Type(cursor), "clang_getCanonicalType");
                long size = library.Measure(type, "clang_Type_getSizeOf");
                if (size is not (1 or 2 or 4 or 8))
                {
                    continue;
                }

                // As pgrx 0.20.1 types them, a 64-bit unsigned value is usize and a signed one i64.
                string representation = (unsigned, size) switch
                {
                    (true, 8) => "usize",
                    _ => (unsigned ? "u" : "i") + (size * 8).ToString(CultureInfo.InvariantCulture),
                };
                string expression = unsigned ? unchecked((ulong)value).ToString(CultureInfo.InvariantCulture)
                    : value.ToString(CultureInfo.InvariantCulture);
                constants[spelling[Prefix.Length..]] = new NativeBindingConstant(representation, expression);
            }
        }

        await using Stream output = Console.OpenStandardOutput();
        await JsonSerializer.SerializeAsync(output, constants);
    }
}

/// <summary>
/// Names the probe's serialized AST, the libclang module and the macros it evaluates.
/// </summary>
/// <param name="Ast">The probe's serialized AST.</param>
/// <param name="Library">The libclang module.</param>
/// <param name="Names">The macros.</param>
internal sealed record NativeMacroProbeRequest(string Ast, string Library, IReadOnlyList<string> Names);

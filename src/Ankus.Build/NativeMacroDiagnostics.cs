using System.Globalization;
using System.Text.RegularExpressions;

namespace Ankus.Build;

/// <summary>
/// Reads what Clang's diagnostics say about a macro's placeholder operands and results, and spells the C types they name.
/// </summary>
internal static partial class NativeMacroDiagnostics
{
    /// <summary>
    /// Begins the name of each probe function.
    /// </summary>
    internal const string Probe = "ankus_macro_probe_";

    /// <summary>
    /// Begins the name of each placeholder struct an untyped operand starts as.
    /// </summary>
    internal const string Hole = "ankus_hole_";

    /// <summary>
    /// Names the struct whose diagnostic reports a probe's result type.
    /// </summary>
    internal const string ResultMarker = "struct ankus_result_type";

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

    /// <summary>
    /// Says whether a type is a builtin arithmetic type, such as a literal's int, which says nothing about the type an
    /// operand is meant to have.
    /// </summary>
    internal static bool Builtin(string type)
        => type is "int" or "unsigned int" or "long" or "unsigned long" or "long long" or "unsigned long long" or "short" or
            "unsigned short" or "char" or "signed char" or "unsigned char" or "double" or "float";

    /// <summary>
    /// Drops a result's own qualifiers, which have no effect on a value.
    /// </summary>
    internal static string Unqualified(string type)
    {
        while (!type.Contains('*', StringComparison.Ordinal) && (type.StartsWith("const ", StringComparison.Ordinal) ||
            type.StartsWith("volatile ", StringComparison.Ordinal)))
        {
            type = type[(type.IndexOf(' ', StringComparison.Ordinal) + 1)..];
        }

        return type;
    }

    /// <summary>
    /// Spells a type a wrapper can declare, passing an array as a pointer to its first element as a C function parameter
    /// adjusts it, or returns null for a type no declaration can name.
    /// </summary>
    internal static string? Usable(string type)
    {
        if (type.Contains("(unnamed", StringComparison.Ordinal) || type.Contains("(anonymous", StringComparison.Ordinal) ||
            type.Contains(Hole, StringComparison.Ordinal) || type.Contains("ankus_result_type", StringComparison.Ordinal))
        {
            return null;
        }

        Match array = ArrayType().Match(type);
        return array.Success ? array.Groups[1].Value.TrimEnd() + " *" : type;
    }

    /// <summary>
    /// Matches Clang 22's size and pointer-difference sugar with the type it stands for.
    /// </summary>
    [GeneratedRegex(@"'(?:__size_t|__signed_size_t|__ptrdiff_t)' \(aka '(?<type>[^']+)'\)")]
    internal static partial Regex SizeSugar();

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

    /// <summary>
    /// Reads the result type a probe's marker diagnostic reports, unless a placeholder makes the report incomplete.
    /// </summary>
    internal static string? Reported(string message)
        => ResultType().Match(message) is { Success: true } typed && !message.Contains(Hole, StringComparison.Ordinal) ? typed.Groups["type"].Value : null;

    /// <summary>
    /// Says whether a diagnostic reports a bare return in a function that returns a value.
    /// </summary>
    internal static bool ReturnsNothing(string message) => VoidReturn().IsMatch(message);

    /// <summary>
    /// Says whether a diagnostic reports a return of a type other than Datum.
    /// </summary>
    internal static bool ReturnsOther(string message) => DatumReturn().IsMatch(message) && !message.Contains(Hole, StringComparison.Ordinal);

    /// <summary>
    /// Reads the type operand a result points to, which the wrapper returns as void *.
    /// </summary>
    internal static string? PointsToType(string result) => TypeResult().Match(result) is { Success: true } typed ? typed.Groups["name"].Value : null;

    private static int Index(Group hole) => int.Parse(hole.Value, NumberStyles.None, CultureInfo.InvariantCulture);

    /// <summary>
    /// Reads the type a parameter, an initialization or a return requires of a placeholder, with the pointers the
    /// placeholder has.
    /// </summary>
    internal static (int Hole, string Type, int Pointers)? Required(string message)
    {
        Regex[] patterns = [Passing(), Initializing(), Returning()];
        return patterns.Select(pattern => pattern.Match(message)).FirstOrDefault(static match => match.Success) is Match match
            ? (Index(match.Groups["hole"]), match.Groups["type"].Value, match.Groups["stars"].Length / 2) : null;
    }

    /// <summary>
    /// Reads the type assigned to a placeholder.
    /// </summary>
    internal static (int Hole, string Type)? Assigned(string message)
        => AssignedFrom().Match(message) is { Success: true } assigned ? (Index(assigned.Groups["hole"]), assigned.Groups["type"].Value) : null;

    /// <summary>
    /// Reads the operands of a binary operator, with each one's placeholder if it has one.
    /// </summary>
    internal static (int? LeftHole, string Left, int? RightHole, string Right)? Paired(string message)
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

    /// <summary>
    /// Reads the placeholder a diagnostic reports dereferenced or subscripted.
    /// </summary>
    internal static int? Dereferenced(string message) => Indirection().Match(message) is { Success: true } indirection ? Index(indirection.Groups["hole"]) : null;

    /// <summary>
    /// Reads the placeholder a diagnostic reports used where an arithmetic or pointer value is required.
    /// </summary>
    internal static int? Arithmetic(string message)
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
}

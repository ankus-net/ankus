using System.Globalization;
using System.Text;

namespace Ankus.Build;

internal static partial class NativeBindingRecordCSharp
{
    private sealed partial class Writer
    {
        /// <summary>
        /// Emits the object-like macro constants that the selected headers define, with the values this target's headers
        /// give them, as pgrx exposes them in <c>pg_sys</c>.
        /// </summary>
        /// <param name="constants">The constants derived from the selected headers, as bindgen spells them.</param>
        private void Constants(IReadOnlyDictionary<string, NativeBindingConstant> constants)
        {
            List<(string Name, string Type, string Literal)> members = [];
            foreach ((string name, NativeBindingConstant constant) in constants.OrderBy(static pair => pair.Key, StringComparer.Ordinal))
            {
                if (NativeBindingRecordCSharpConstants.TryConstant(constant, out string? type, out string? literal))
                {
                    members.Add((name, type, literal));
                }
            }

            // PostgreSQL 19 turned the BUFFER_LOCK_* macros into members of the BufferLockMode enum that LockBuffer takes.
            // As pgrx re-exports them, they stay constants under their old names, typed as that enum.
            foreach ((int index, string enumeration) in _declarations.Where(pair => pair.Value == "BufferLockMode" &&
                graph.Declarations[pair.Key].Kind == "enum"))
            {
                foreach (NativeRecordConstant member in graph.Declarations[index].EnumValues)
                {
                    if (!constants.ContainsKey(member.Name))
                    {
                        members.Add((member.Name, "@" + enumeration, "@" + enumeration + ".@" + member.Name));
                    }
                }
            }

            members.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
            if (members.Count == 0)
            {
                return;
            }

            Document("NativeConstants");
            Summary("Holds the object-like macro constants that the selected PostgreSQL headers define, with this target's values.");
            Line("public static partial class NativeConstants\n{");
            foreach ((string name, string type, string literal) in members)
            {
                // Each constant has its own document, as each method does, so no generated document grows too large to open.
                Member("NativeConstants." + name);
                Line($"    /// <summary>\n    /// <c>{name}</c> from the PostgreSQL headers.\n    /// </summary>");
                Line($"    public const {type} @{name} = {literal};");
            }

            Line(NativeBindingDocuments.EndMarker);
            Line("}\n");
        }
    }
}

/// <summary>
/// Converts bindgen's spellings of PostgreSQL macro constants into C# constants.
/// </summary>
internal static class NativeBindingRecordCSharpConstants
{
    /// <summary>
    /// Converts a constant's bindgen representation and literal into a C# type and literal.
    /// </summary>
    /// <param name="constant">The constant.</param>
    /// <param name="type">The C# type.</param>
    /// <param name="literal">The C# literal.</param>
    /// <returns>Whether the constant is a plain literal of a representation C# can hold.</returns>
    internal static bool TryConstant(NativeBindingConstant constant, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? type,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? literal)
    {
        string representation = constant.Representation.Replace(" ", string.Empty, StringComparison.Ordinal);
        string expression = constant.Expression.Trim();
        type = null;
        literal = null;
        switch (representation)
        {
            case "&::core::ffi::CStr" when expression.StartsWith("c\"", StringComparison.Ordinal) && expression.EndsWith('"'):
                type = "string";
                return TryString(expression[2..^1], out literal);
            case "&str" when expression.Length >= 2 && expression[0] == '"' && expression[^1] == '"':
                type = "string";
                return TryString(expression[1..^1], out literal);
            case "f64":
                if (!double.TryParse(expression, NumberStyles.Float, CultureInfo.InvariantCulture, out double floating) || !double.IsFinite(floating))
                {
                    return false;
                }

                type = "double";
                literal = floating.ToString("R", CultureInfo.InvariantCulture) + "d";
                return true;
            case "Oid" when expression.StartsWith("Oid(", StringComparison.Ordinal) && expression.EndsWith(')'):
                return TryInteger(expression[4..^1], "uint", uint.MinValue, uint.MaxValue, out type, out literal);
            case "i8":
                return TryInteger(Unsuffixed(expression, "i8"), "sbyte", sbyte.MinValue, sbyte.MaxValue, out type, out literal);
            case "u8":
                return TryInteger(Unsuffixed(expression, "u8"), "byte", byte.MinValue, byte.MaxValue, out type, out literal);
            case "i16":
                return TryInteger(Unsuffixed(expression, "i16"), "short", short.MinValue, short.MaxValue, out type, out literal);
            case "u16":
                return TryInteger(Unsuffixed(expression, "u16"), "ushort", ushort.MinValue, ushort.MaxValue, out type, out literal);
            case "i32":
                return TryInteger(Unsuffixed(expression, "i32"), "int", int.MinValue, int.MaxValue, out type, out literal);
            case "u32" or "Oid":
                return TryInteger(Unsuffixed(expression, "u32"), "uint", uint.MinValue, uint.MaxValue, out type, out literal);
            case "i64" or "isize":
                return TryInteger(Unsuffixed(expression, representation), "long", long.MinValue, long.MaxValue, out type, out literal);
            case "u64" or "usize":
                // Every supported target is 64-bit, so usize is ulong.
                return TryInteger(Unsuffixed(expression, representation), "ulong", ulong.MinValue, ulong.MaxValue, out type, out literal);
            default:
                return false;
        }
    }

    private static string Unsuffixed(string expression, string suffix)
        => expression.EndsWith(suffix, StringComparison.Ordinal) ? expression[..^suffix.Length] : expression;

    private static bool TryInteger(string digits, string name, decimal minimum, decimal maximum, out string? type, out string? literal)
    {
        type = null;
        literal = null;
        if (!decimal.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out decimal value) ||
            value < minimum || value > maximum)
        {
            return false;
        }

        type = name;
        // The minimum signed values can't be negated literals in C#, so they come from the type.
        string suffix = name switch
        {
            "uint" => "U",
            "long" => "L",
            "ulong" => "UL",
            _ => string.Empty,
        };
        literal = value == minimum && minimum < 0 ? name + ".MinValue" : value.ToString(CultureInfo.InvariantCulture) + suffix;
        return true;
    }

    /// <summary>
    /// Decodes a Rust string or C string literal's body and writes it as a C# literal.
    /// </summary>
    private static bool TryString(string body, out string? literal)
    {
        literal = null;
        var bytes = new List<byte>();
        for (int index = 0; index < body.Length; index++)
        {
            char character = body[index];
            if (character != '\\')
            {
                if (character > 0x7F)
                {
                    bytes.AddRange(Encoding.UTF8.GetBytes(character.ToString()));
                }
                else
                {
                    bytes.Add((byte)character);
                }

                continue;
            }

            if (++index >= body.Length)
            {
                return false;
            }

            switch (body[index])
            {
                case 'n': bytes.Add((byte)'\n'); break;
                case 'r': bytes.Add((byte)'\r'); break;
                case 't': bytes.Add((byte)'\t'); break;
                case '0': bytes.Add(0); break;
                case '\\': bytes.Add((byte)'\\'); break;
                case '"': bytes.Add((byte)'"'); break;
                case '\'': bytes.Add((byte)'\''); break;
                case 'x' when index + 2 < body.Length &&
                    byte.TryParse(body.AsSpan(index + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte hex):
                    bytes.Add(hex);
                    index += 2;
                    break;
                default:
                    return false;
            }
        }

        string text;
        try
        {
            text = new UTF8Encoding(false, true).GetString([.. bytes]);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        var builder = new StringBuilder("\"");
        foreach (char character in text)
        {
            builder.Append(character switch
            {
                '"' => "\\\"",
                '\\' => "\\\\",
                _ when character < 0x20 || character == 0x7F => "\\u" + ((int)character).ToString("X4", CultureInfo.InvariantCulture),
                _ => character.ToString(),
            });
        }

        literal = builder.Append('"').ToString();
        return true;
    }
}

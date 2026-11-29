namespace Ankus.Build;

/// <summary>
/// Ports pgrx 0.20.1's rustdoc pass over C documentation comments, which keeps rustdoc from compiling their examples as
/// Rust doctests. Doxygen code blocks and fences without a language become <c>text</c> fences, and no line outside a fence
/// keeps the indentation that would make it code.
/// </summary>
internal static class NativeBindingDocumentation
{
    /// <summary>
    /// Rewrites one comment that bindgen has already stripped of its C comment markers.
    /// </summary>
    /// <param name="comment">The preprocessed comment.</param>
    /// <returns>The rewritten comment.</returns>
    internal static string Rustdoc(string comment)
    {
        var lines = new List<string>();
        List<string>? doxygen = null;
        string? fence = null;
        foreach (string line in Lines(comment))
        {
            string trimmed = line.TrimStart();
            if (doxygen is not null)
            {
                if (trimmed.StartsWith("\\endcode", StringComparison.Ordinal) || trimmed.StartsWith("@endcode", StringComparison.Ordinal))
                {
                    FenceText(lines, doxygen);
                    doxygen = null;
                }
                else
                {
                    doxygen.Add(line);
                }
            }
            else if (fence is not null)
            {
                lines.Add(line);
                if (trimmed.StartsWith(fence, StringComparison.Ordinal) &&
                    trimmed[fence.Length..].All(character => character == fence[0] || char.IsWhiteSpace(character)))
                {
                    fence = null;
                }
            }
            else if (DoxygenStart(trimmed) is string first)
            {
                first = first.Trim();
                doxygen = first.Length == 0 ? [] : [first];
            }
            else if (FenceOpen(trimmed) is (string run, string info))
            {
                lines.Add(run + (IsRustInfo(info) ? "text" : info));
                fence = run;
            }
            else
            {
                lines.Add(trimmed);
            }
        }

        // An unterminated Doxygen block still holds code; Markdown closes an unterminated fence at the end.
        if (doxygen is not null)
        {
            FenceText(lines, doxygen);
        }

        return string.Join("\n", lines);
    }

    /// <summary>
    /// Splits text into lines as Rust's <c>str::lines</c> does: without a final empty line or line-ending carriage returns.
    /// </summary>
    private static List<string> Lines(string text)
    {
        string[] parts = text.Split('\n');
        var lines = new List<string>(parts.Length);
        for (int index = 0; index < parts.Length; index++)
        {
            // The last part ends without a line feed, so it keeps a carriage return and is no line when empty.
            bool ended = index < parts.Length - 1;
            if (ended || parts[index].Length != 0)
            {
                lines.Add(ended && parts[index].EndsWith('\r') ? parts[index][..^1] : parts[index]);
            }
        }

        return lines;
    }

    /// <summary>
    /// Gets the code after a line's opening Doxygen <c>\code</c> or <c>@code</c>, without any <c>{.lang}</c>, or null when the
    /// line opens no block. A line that also closes the block is inline code.
    /// </summary>
    private static string? DoxygenStart(string line)
    {
        string rest;
        if (line.StartsWith("\\code", StringComparison.Ordinal) || line.StartsWith("@code", StringComparison.Ordinal))
        {
            rest = line[5..];
        }
        else
        {
            return null;
        }

        if (rest.StartsWith('{'))
        {
            int close = rest.IndexOf('}', StringComparison.Ordinal);
            if (close < 0)
            {
                return null;
            }

            rest = rest[(close + 1)..];
        }
        else if (rest.Length != 0 && !char.IsWhiteSpace(rest[0]))
        {
            return null;
        }

        return rest.Contains("\\endcode", StringComparison.Ordinal) || rest.Contains("@endcode", StringComparison.Ordinal) ? null : rest;
    }

    /// <summary>
    /// Gets a Markdown fence's delimiter run and info string, or null when the line opens no fence.
    /// </summary>
    private static (string Run, string Info)? FenceOpen(string line)
    {
        if (line.Length == 0 || line[0] is not ('`' or '~'))
        {
            return null;
        }

        char delimiter = line[0];
        int run = line.Length - line.TrimStart(delimiter).Length;
        return run >= 3 ? (line[..run], line[run..].Trim()) : null;
    }

    /// <summary>
    /// Determines whether rustdoc would test a fenced block with this info string.
    /// </summary>
    private static bool IsRustInfo(string info)
        => info.Length == 0 || info.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).All(static word =>
            word is "rust" or "ignore" or "no_run" or "should_panic" or "compile_fail" or "test_harness" ||
            word.StartsWith("edition", StringComparison.Ordinal));

    /// <summary>
    /// Fences code as text, with a backtick run longer than any inside it.
    /// </summary>
    private static void FenceText(List<string> lines, List<string> code)
    {
        int longest = 0;
        foreach (string line in code)
        {
            int run = 0;
            foreach (char character in line)
            {
                run = character == '`' ? run + 1 : 0;
                longest = Math.Max(longest, run);
            }
        }

        string fence = new('`', Math.Max(longest, 2) + 1);
        lines.Add(fence + "text");
        lines.AddRange(code);
        lines.Add(fence);
    }
}

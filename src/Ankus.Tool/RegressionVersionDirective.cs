using System.Globalization;
using System.Text;

namespace Ankus.Tool;

/// <summary>
/// A comment line in a regression test's SQL that restricts the PostgreSQL majors it runs on, such as
/// <c>-- pgrx-regress-skip pg15 pg16</c> or <c>-- pgrx-regress-only pg17 pg18</c>, as cargo-pgrx reads it.
/// </summary>
/// <param name="Only">Whether the test runs only on the listed majors, rather than on every major but them.</param>
/// <param name="Majors">The listed majors, in their written order.</param>
internal sealed record RegressionVersionDirective(bool Only, IReadOnlyList<int> Majors)
{
    private const string SkipKeyword = "pgrx-regress-skip";
    private const string OnlyKeyword = "pgrx-regress-only";

    /// <summary>
    /// Reports whether the directive keeps the test from running on a major.
    /// </summary>
    /// <param name="major">The selected PostgreSQL major.</param>
    /// <returns>Whether the test is skipped there.</returns>
    internal bool Skips(int major) => Only != Majors.Contains(major);

    /// <summary>
    /// Formats the directive as cargo-pgrx reports it, such as <c>skip pg15 pg16</c>.
    /// </summary>
    /// <returns>The directive's kind and majors.</returns>
    public override string ToString()
        => (Only ? "only" : "skip") + string.Concat(Majors.Select(static major => string.Create(CultureInfo.InvariantCulture, $" pg{major}")));

    /// <summary>
    /// Reads the directive from a test's SQL file. A directive must be a comment on its own line, and the last of several
    /// applies. A label must look like <c>pg17</c>; one naming a major Ankus doesn't support is accepted, so test files stay
    /// valid as supported majors change.
    /// </summary>
    /// <param name="path">The SQL file, which need not be UTF-8.</param>
    /// <returns>The directive, or null when the file has none.</returns>
    internal static RegressionVersionDirective? Read(string path)
    {
        try
        {
            return Parse(Encoding.Latin1.GetString(File.ReadAllBytes(path)));
        }
        catch (FormatException error)
        {
            throw new ArgumentException($"{path}: {error.Message}", error);
        }
    }

    /// <summary>
    /// Finds the directive in a test's SQL text.
    /// </summary>
    /// <param name="sql">The SQL text.</param>
    /// <returns>The last directive, or null when there is none.</returns>
    internal static RegressionVersionDirective? Parse(string sql)
    {
        RegressionVersionDirective? directive = null;
        string[] lines = sql.Split('\n');
        for (int index = 0; index < lines.Length; index++)
        {
            string line = lines[index].Trim();
            if (!line.StartsWith("--", StringComparison.Ordinal))
            {
                continue;
            }

            string[] words = line[2..].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (words.Length == 0 || words[0] is not (SkipKeyword or OnlyKeyword))
            {
                continue;
            }

            int number = index + 1;
            var majors = new List<int>();
            foreach (string word in words.Skip(1))
            {
                if (!TryParseMajor(word, out int major))
                {
                    throw new FormatException(string.Create(CultureInfo.InvariantCulture,
                        $"line {number}: invalid PostgreSQL version '{word}' in '{words[0]}', expected a label such as 'pg17'"));
                }

                majors.Add(major);
            }

            if (majors.Count == 0)
            {
                throw new FormatException(string.Create(CultureInfo.InvariantCulture,
                    $"line {number}: '{words[0]}' needs at least one PostgreSQL version, such as 'pg17'"));
            }

            directive = new RegressionVersionDirective(words[0] == OnlyKeyword, majors);
        }

        return directive;
    }

    private static bool TryParseMajor(string label, out int major)
    {
        major = 0;
        return label.StartsWith("pg", StringComparison.Ordinal) && label.Length > 2 && label[2..].All(char.IsAsciiDigit) &&
            int.TryParse(label[2..], NumberStyles.None, CultureInfo.InvariantCulture, out major);
    }
}

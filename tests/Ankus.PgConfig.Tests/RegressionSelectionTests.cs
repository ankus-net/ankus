using Ankus.Tool;

namespace Ankus.PgConfig.Tests;

/// <summary>
/// Verifies regression test selection and version directives against cargo-pgrx's own regress unit tests.
/// </summary>
/// <param name="context">The per-test context.</param>
[TestClass]
public sealed class RegressionSelectionTests(TestContext context)
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "ankus-regress-selection-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Removes the temporary suite.
    /// </summary>
    [TestCleanup]
    public void Cleanup()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>
    /// Several names select the tests matching the first, then the second and so on, each test once at its first match,
    /// as cargo-pgrx's <c>filter_tests_orders_tests_by_first_matching_filter</c> checks; setup is never selected.
    /// </summary>
    [TestMethod]
    public async Task NamesSelectInCommandLineOrderOnce()
    {
        RegressionSuite suite = await CreateSuiteAsync("arrays", "cursor", "setup", "spi_cursor", "strings", "types");
        (string[] selected, string[] unmatched) = suite.Select(["str", "cursor", "spi", "arr"]);
        Assert.IsEmpty(unmatched);
        Assert.AreSequenceEqual(["strings", "cursor", "spi_cursor", "arrays"], selected);
    }

    /// <summary>
    /// Every name that matches nothing is reported in order, as cargo-pgrx's <c>filter_tests_reports_each_unmatched_filter</c>
    /// checks, and no names select every ordinary test.
    /// </summary>
    [TestMethod]
    public async Task UnmatchedNamesAreEachReported()
    {
        RegressionSuite suite = await CreateSuiteAsync("setup", "arrays", "cursor");
        (string[] selected, string[] unmatched) = suite.Select(["arr", "typo", "cursr"]);
        Assert.AreSequenceEqual(["typo", "cursr"], unmatched);
        Assert.AreSequenceEqual(["arrays"], selected);
        (string[] all, string[] none) = suite.Select([]);
        Assert.IsEmpty(none);
        Assert.AreSequenceEqual(["arrays", "cursor"], all);
    }

    /// <summary>
    /// Only a file named exactly <c>setup.sql</c> is setup; <c>post_setup.sql</c> and <c>user_setup.sql</c> are ordinary
    /// tests in file order, as cargo-pgrx's <c>order_test_files_only_treats_exact_setup_name_as_setup</c> checks.
    /// </summary>
    [TestMethod]
    public async Task OnlyTheExactSetupNameIsSetup()
    {
        RegressionSuite suite = await CreateSuiteAsync("post_setup", "b", "user_setup", "setup", "a");
        Assert.AreSequenceEqual(["a", "b", "post_setup", "user_setup"], suite.Select([]).Selected);
        Assert.Contains("setup", suite.Names);
    }

    /// <summary>
    /// A directive skips the listed majors or runs only on them, formats as cargo-pgrx reports it, must be a comment on its
    /// own line, and the last of several applies; a file without one has none.
    /// </summary>
    [TestMethod]
    public void DirectivesSkipOrSelectMajors()
    {
        Assert.IsNull(RegressionVersionDirective.Parse("SELECT 1;\n-- a comment\n"));
        RegressionVersionDirective skip = RegressionVersionDirective.Parse("-- pgrx-regress-skip pg15 pg16\nSELECT 1;")!;
        Assert.IsTrue(skip.Skips(15) && skip.Skips(16) && !skip.Skips(17));
        Assert.AreEqual("skip pg15 pg16", skip.ToString());
        RegressionVersionDirective only = RegressionVersionDirective.Parse("  --  pgrx-regress-only   pg17 pg18\r\n")!;
        Assert.IsTrue(only.Skips(16) && !only.Skips(17) && !only.Skips(18) && only.Skips(19));
        Assert.AreEqual("only pg17 pg18", only.ToString());
        Assert.IsNull(RegressionVersionDirective.Parse("SELECT 1; -- pgrx-regress-skip pg15"));
        Assert.AreEqual("only pg18", RegressionVersionDirective.Parse("-- pgrx-regress-skip pg15\n-- pgrx-regress-only pg18\n")!.ToString());
    }

    /// <summary>
    /// A label for a major Ankus doesn't support is accepted, so test files stay valid as supported majors change, while a
    /// label that isn't a version, or a directive with none, is an error naming its line.
    /// </summary>
    /// <param name="sql">The test's SQL.</param>
    /// <param name="message">The expected error.</param>
    [TestMethod]
    [DataRow("-- pgrx-regress-skip pg17 p9999", "line 1: invalid PostgreSQL version 'p9999' in 'pgrx-regress-skip', expected a label such as 'pg17'")]
    [DataRow("SELECT 1;\n-- pgrx-regress-only pg", "line 2: invalid PostgreSQL version 'pg' in 'pgrx-regress-only', expected a label such as 'pg17'")]
    [DataRow("-- pgrx-regress-skip 17", "line 1: invalid PostgreSQL version '17' in 'pgrx-regress-skip', expected a label such as 'pg17'")]
    [DataRow("-- pgrx-regress-only", "line 1: 'pgrx-regress-only' needs at least one PostgreSQL version, such as 'pg17'")]
    public void MalformedDirectivesFailWithTheirLine(string sql, string message)
    {
        RegressionVersionDirective unsupported = RegressionVersionDirective.Parse("-- pgrx-regress-skip pg13 pg25")!;
        Assert.IsFalse(unsupported.Skips(17));
        Assert.AreEqual(message, Assert.ThrowsExactly<FormatException>(() => RegressionVersionDirective.Parse(sql)).Message);
    }

    private async Task<RegressionSuite> CreateSuiteAsync(params string[] names)
    {
        string sql = Path.Join(_root, "pg_regress", "sql");
        Directory.CreateDirectory(sql);
        foreach (string name in names)
        {
            await File.WriteAllTextAsync(Path.Join(sql, name + ".sql"), "SELECT 1;\n", context.CancellationToken);
        }

        return new RegressionSuite(Path.Join(_root, "Probe.csproj"));
    }
}

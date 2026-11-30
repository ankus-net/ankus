namespace Ankus.PgConfig.Tests;

/// <summary>
/// Checks SQL migration fragments with pgrx's own <c>migrate</c> test cases: IDs, dependencies, ordering, assembly, versions
/// and the checks.
/// </summary>
[TestClass]
public sealed class MigrationFragmentTests
{
    /// <summary>
    /// A leading number is a fragment's ID, and otherwise the part before the first period is.
    /// </summary>
    [TestMethod]
    public void FragmentIdsComeFromTheirNames()
    {
        Assert.AreEqual(new MigrationFragmentId(6099, null), MigrationFragmentId.Parse("6099.rename_solve_mvcc_to_visibility.sql"));
        Assert.AreEqual(new MigrationFragmentId(123, null), MigrationFragmentId.Parse("123.sql"));
        Assert.AreEqual(new MigrationFragmentId(null, "add_vector_index"), MigrationFragmentId.Parse("add_vector_index.sql"));
        Assert.IsLessThan(0, new MigrationFragmentId(9999, null).CompareTo(new MigrationFragmentId(null, "a")));
    }

    /// <summary>
    /// Dependencies come from line and block comments, as IDs with or without <c>#</c> and as file names, without repeats.
    /// </summary>
    [TestMethod]
    public void DependenciesComeFromBothCommentForms()
    {
        List<MigrationDependency> dependencies = MigrationFragments.ParseDependencies(
            "-- depends-on: 6099, 6120\n/* depends-on: #6221, other.sql */\n-- DEPENDS-ON: 6099\nSELECT 1;\n");
        Assert.AreSequenceEqual(["6099", "6120", "6221", "other.sql"], [.. dependencies.Select(static dependency => dependency.ToString())]);
        Assert.IsNull(dependencies[3].Id);
    }

    /// <summary>
    /// Fragments run after their prerequisites and otherwise by ID, numbers first, then by file name; a cycle fails.
    /// </summary>
    [TestMethod]
    public void FragmentsSortByDependencyThenId()
    {
        List<MigrationFragment> sorted = MigrationFragments.Sort(
        [
            Fragment("b.sql", ""),
            Fragment("102.add_greeting_log.sql", ""),
            Fragment("98.index_shouted_greetings.sql", "-- depends-on: 102\n"),
            Fragment("101.add_shout.sql", ""),
            Fragment("101.add_alias.sql", ""),
        ]);
        Assert.AreSequenceEqual(["101.add_alias.sql", "101.add_shout.sql", "102.add_greeting_log.sql", "98.index_shouted_greetings.sql", "b.sql"],
            [.. sorted.Select(static fragment => fragment.FileName)]);
        InvalidOperationException error = Assert.ThrowsExactly<InvalidOperationException>(() =>
            MigrationFragments.Sort([Fragment("101.a.sql", "-- depends-on: 102\n"), Fragment("102.b.sql", "-- depends-on: 101\n")]));
        Assert.Contains("circular", error.Message);
    }

    /// <summary>
    /// An assembled script guards against psql, and each fragment sits under a banner whose marker names it.
    /// </summary>
    [TestMethod]
    public void AssembledScriptsMarkEachFragment()
    {
        string script = MigrationFragments.Assemble("my_ext", "1.1.0", [Fragment("101.add_shout.sql", "\nCREATE FUNCTION shout();\n\n")]);
        Assert.AreEqual("\\echo Use \"ALTER EXTENSION my_ext UPDATE TO '1.1.0'\" to load this file. \\quit\n\n" +
            "-- ============================================================================\n-- Fragment: 101.add_shout.sql\n" +
            "-- ============================================================================\nCREATE FUNCTION shout();\n", script);
    }

    /// <summary>
    /// Versions pad to three parts, order as semantic versions, and the target is the extension's version when it is
    /// newer than every script, or the next patch.
    /// </summary>
    [TestMethod]
    public void VersionsOrderAndChooseTheTarget()
    {
        Assert.IsTrue(MigrationVersion.Parse("1.2")! > MigrationVersion.Parse("1.1.9")!);
        Assert.IsTrue(MigrationVersion.Parse("v2")! > MigrationVersion.Parse("1.9")!);
        Assert.IsTrue(MigrationVersion.Parse("1.0.0-beta")!.IsPrerelease);
        Assert.IsTrue(MigrationVersion.Parse("1.0.0-beta")! < MigrationVersion.Parse("1.0.0")!);
        Assert.IsNull(MigrationVersion.Parse("one"));
        Assert.AreEqual("1.1.1", MigrationVersion.Parse("1.1")!.NextPatch().Label);
        Assert.AreEqual(MigrationVersion.Parse("1.1.0"), MigrationScript.TargetOf("my_ext--1.0.0--1.1.0.sql", "my_ext"));
        Assert.IsNull(MigrationScript.TargetOf("my_ext--1.1.0.sql", "my_ext"));
        MigrationScript[] scripts = [new(MigrationVersion.Parse("1.1.0")!, "my_ext--1.0.0--1.1.0.sql")];
        Assert.AreEqual("1.1.1", MigrationScript.ResolveTarget(scripts, null, MigrationVersion.Parse("1.1.0")!).Label);
        Assert.AreEqual("1.2.0", MigrationScript.ResolveTarget(scripts, null, MigrationVersion.Parse("1.2.0")!).Label);
        Assert.AreEqual("2.0", MigrationScript.ResolveTarget(scripts, "v2.0", MigrationVersion.Parse("1.2.0")!).Label);
    }

    /// <summary>
    /// The objects a statement touches skip comments, strings and function bodies, and normalize routine argument types.
    /// </summary>
    [TestMethod]
    public void TouchedObjectsIgnoreBodiesAndNormalizeArguments()
    {
        List<MigrationObject> objects = MigrationSql.TouchedObjects("""
            \echo nothing
            COMMENT ON TABLE t IS 'CREATE TABLE fake (x int);';
            CREATE OR REPLACE FUNCTION s.f(IN a integer, b timestamp with time zone DEFAULT now(), OUT c text, d numeric(10,2)[])
                RETURNS int AS $body$ CREATE TABLE inner_table (id int); $body$ LANGUAGE sql;
            DROP TABLE IF EXISTS a, "Quoted";
            CREATE UNIQUE INDEX CONCURRENTLY i ON ONLY s.t (x);
            ALTER OPERATOR === (int, int) OWNER TO x;
            """);
        Assert.AreSequenceEqual(["FUNCTION f(int4, timestamptz, numeric[])", "TABLE a", "TABLE Quoted", "INDEX i", "TABLE t", "OPERATOR ==="],
            [.. objects.Select(static item => item.ToString())]);
        Assert.AreEqual(MigrationVerb.Replace, objects[0].Verb);
    }

    /// <summary>
    /// A fragment that touches another's new object without declaring it is reported, through every spelling pgrx's test
    /// covers, and a declaration or transitive one silences it.
    /// </summary>
    /// <param name="create">The first fragment's SQL.</param>
    /// <param name="touch">The second fragment's SQL.</param>
    [TestMethod]
    [DataRow("CREATE TABLE t1 (id int);", "ALTER TABLE t1 ADD COLUMN name text;")]
    [DataRow("CREATE TABLE IF NOT EXISTS t (id int);", "ALTER TABLE t ADD COLUMN x int;")]
    [DataRow("CREATE TABLE t (id int);", "ALTER TABLE ONLY t ADD COLUMN x int;")]
    [DataRow("CREATE TABLE t (id int);", "CREATE INDEX i ON t (id);")]
    [DataRow("CREATE FUNCTION f(a numeric(10,2)) RETURNS int;", "DROP FUNCTION f(numeric);")]
    [DataRow("CREATE FUNCTION f(a integer) RETURNS int;", "DROP FUNCTION f(int);")]
    [DataRow("CREATE FUNCTION s.f() RETURNS int;", "DROP FUNCTION f();")]
    [DataRow("CREATE FUNCTION f(int) RETURNS int;", "DROP FUNCTION f;")]
    [DataRow("COMMENT ON TABLE t IS 'a -- b';\nCREATE TABLE u (id int);", "DROP TABLE u;")]
    public void UndeclaredDependenciesAreReported(string create, string touch)
    {
        List<ExtensionMigrationIssue> issues = Lint([("101.a.sql", create), ("102.b.sql", touch)]);
        ExtensionMigrationIssue issue = Assert.ContainsSingle(issues);
        Assert.AreEqual(ExtensionMigrationRule.UndeclaredDependency, issue.Rule);
        Assert.AreEqual("102.b.sql", issue.FileName);
        Assert.Contains("from fragment `101`", issue.Message);
        Assert.IsEmpty(Lint([("101.a.sql", create), ("102.b.sql", "-- depends-on: 101\n" + touch)]));
    }

    /// <summary>
    /// Independent objects, bodies, transitive dependencies, a drop before a recreate, and fragments sharing an ID raise
    /// nothing.
    /// </summary>
    [TestMethod]
    public void UnrelatedFragmentsPass()
    {
        Assert.IsEmpty(Lint([("101.a.sql", "CREATE TABLE IF NOT EXISTS a (id int);"), ("102.b.sql", "CREATE TABLE IF NOT EXISTS b (id int);")]));
        Assert.IsEmpty(Lint([("101.a.sql", "CREATE UNIQUE INDEX a ON t1 (x);"), ("102.b.sql", "CREATE UNIQUE INDEX b ON t2 (y);")]));
        Assert.IsEmpty(Lint([("101.a.sql", "CREATE FUNCTION f(int) RETURNS int;"), ("102.b.sql", "CREATE FUNCTION f(text) RETURNS int;")]));
        const string Body = "AS $$ BEGIN PERFORM 1; CREATE TABLE scratch (id int); END $$ LANGUAGE plpgsql;";
        Assert.IsEmpty(Lint([("101.a.sql", "CREATE FUNCTION g() RETURNS void " + Body), ("102.b.sql", "CREATE FUNCTION h() RETURNS void " + Body)]));
        Assert.IsEmpty(Lint([("101.a.sql", "CREATE TABLE t (id int);"), ("102.b.sql", "-- depends-on: 101\nALTER TABLE t ADD COLUMN x int;"),
            ("103.c.sql", "-- depends-on: 102\nALTER TABLE t ADD COLUMN y int;")]));
        Assert.IsEmpty(Lint([("101.a.sql", "DROP FUNCTION f(int);"), ("102.b.sql", "CREATE FUNCTION f(int) RETURNS text;")], denyMixedObjects: true));
        Assert.IsEmpty(Lint([("101.a.sql", "CREATE TABLE t (id int);"), ("101.b.sql", "ALTER TABLE t ADD COLUMN x int;")]));
    }

    /// <summary>
    /// A fragment that needs a later one is caught even when it names a shipped fragment instead, and an unresolved name
    /// is reported beside it; replacing the same function twice needs an order; a cycle is reported once.
    /// </summary>
    [TestMethod]
    public void OrderingProblemsAreReported()
    {
        (string, string) table = ("102.add_greeting_log.sql", "CREATE TABLE greeting_log (x int);");
        string[] headers = ["", "-- depends-on: 120\n"];
        foreach (ExtensionMigrationIssue issue in headers.Select(header => Assert.ContainsSingle(Lint(
            [("98.index.sql", header + "CREATE INDEX i ON greeting_log (x);"), table], "-- Fragment: 120.shipped.sql\n"))))
        {
            Assert.AreEqual(ExtensionMigrationRule.UndeclaredDependency, issue.Rule);
        }

        Assert.AreSequenceEqual([ExtensionMigrationRule.UnresolvedDependency, ExtensionMigrationRule.UndeclaredDependency],
            [.. Lint([("98.index.sql", "-- depends-on: 120\nCREATE INDEX i ON greeting_log (x);"), table]).Select(static issue => issue.Rule)]);
        Assert.IsEmpty(Lint([("98.index.sql", "-- depends-on: 102\nCREATE INDEX i ON greeting_log (x);"), table]));
        const string Replace = "CREATE OR REPLACE FUNCTION released() RETURNS int;";
        Assert.AreEqual("102.b.sql", Assert.ContainsSingle(Lint([("102.b.sql", Replace), ("101.a.sql", Replace)])).FileName);
        Assert.AreEqual(ExtensionMigrationRule.DagCycle,
            Assert.ContainsSingle(Lint([("101.a.sql", "-- depends-on: 102\n"), ("102.b.sql", "-- depends-on: 101\n")])).Rule);
    }

    /// <summary>
    /// With <c>--deny-mixed-objects</c>, a fragment mixing released and unreleased objects, or unreleased objects of several
    /// fragments, is reported.
    /// </summary>
    [TestMethod]
    public void MixedObjectsAreDenied()
    {
        ExtensionMigrationIssue mixed = Assert.ContainsSingle(Lint([("101.create.sql", "CREATE TABLE unreleased_table (id int);"),
            ("102.mix.sql", "-- depends-on: 101\nALTER TABLE unreleased_table ADD COLUMN a int;\nALTER TABLE released_table ADD COLUMN b text;")],
            denyMixedObjects: true));
        Assert.AreEqual(ExtensionMigrationRule.MixedObjects, mixed.Rule);
        Assert.Contains("mixes modifications to already-released objects (TABLE released_table)", mixed.Message);
        ExtensionMigrationIssue replaced = Assert.ContainsSingle(Lint([("101.a.sql", "CREATE TABLE unreleased_t (id int);"),
            ("102.b.sql", "-- depends-on: 101\nCREATE OR REPLACE FUNCTION released_fn() RETURNS int;\nALTER TABLE unreleased_t ADD COLUMN x int;")],
            denyMixedObjects: true));
        Assert.Contains("FUNCTION released_fn()", replaced.Message);
        ExtensionMigrationIssue several = Assert.ContainsSingle(Lint([("101.a.sql", "CREATE TABLE a (id int);"), ("102.b.sql", "CREATE TABLE b (id int);"),
            ("103.c.sql", "-- depends-on: 101, 102\nALTER TABLE a ADD COLUMN x int;\nALTER TABLE b ADD COLUMN y int;")], denyMixedObjects: true));
        Assert.Contains("multiple prerequisite fragments [101, 102]", several.Message);
    }

    private static MigrationFragment Fragment(string name, string content)
        => new(name, name, MigrationFragmentId.Parse(name), MigrationFragments.ParseDependencies(content), content);

    private static List<ExtensionMigrationIssue> Lint((string Name, string Sql)[] files, string shipped = "", bool denyMixedObjects = false)
    {
        string directory = Directory.CreateTempSubdirectory("ankus-fragments-").FullName;
        try
        {
            string script = Path.Join(directory, "my_ext--1.0.0--1.1.0.sql");
            File.WriteAllText(script, shipped);
            MigrationShippedFragments released = MigrationShippedFragments.FromScripts([new(MigrationVersion.Parse("1.1.0")!, script)]);
            return ExtensionMigrationChecks.Lint(directory, [.. files.Select(static file => Fragment(file.Name, file.Sql))], released, null, denyMixedObjects);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}

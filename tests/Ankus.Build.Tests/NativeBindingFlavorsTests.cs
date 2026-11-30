namespace Ankus.Build.Tests;

/// <summary>
/// Checks the decisions that keep an assert-enabled and a release build of one PostgreSQL version binding the same items,
/// as pgrx 0.20.1 makes them, and the blocklist each pgrx version applies.
/// </summary>
[TestClass]
public sealed class NativeBindingFlavorsTests
{
    /// <summary>
    /// A name only the inspected flavor declares is left out, as is a function with another prototype in the other flavor
    /// and, in an assert-enabled build, a function a release build defines as a macro. Shared names stay.
    /// </summary>
    [TestMethod]
    public void OnlyNamesBothFlavorsDeclareStay()
    {
        var assertMacros = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["USE_ASSERT_CHECKING"] = false,
            ["MEMORY_CONTEXT_CHECKING"] = false,
            ["BLCKSZ"] = false,
            ["Assert"] = true,
        };
        var assertDeclarations = new NativeFlavorDeclarations(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["MemoryContextCheck"] = "void (MemoryContext)",
                ["AssertTransactionIdInAllowableRange"] = "void (TransactionId)",
                ["palloc"] = "void *(Size)",
                ["changed"] = "int (int)",
            },
            ["Debug_copy_parse_plan_trees", "MemoryContextData"], []);
        var releaseMacros = new Dictionary<string, bool>(StringComparer.Ordinal)
        {
            ["BLCKSZ"] = false,
            ["Assert"] = true,
            ["AssertTransactionIdInAllowableRange"] = true,
        };
        var releaseDeclarations = new NativeFlavorDeclarations(
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["palloc"] = "void *(Size)",
                ["changed"] = "long (int)",
            },
            ["MemoryContextData"], []);

        Assert.AreSequenceEqual(
            ["AssertTransactionIdInAllowableRange", "Debug_copy_parse_plan_trees", "MEMORY_CONTEXT_CHECKING", "MemoryContextCheck",
                "USE_ASSERT_CHECKING", "changed"],
            [.. NativeBindingFlavors.Specific(assertMacros, assertDeclarations, releaseMacros, releaseDeclarations, assertEnabled: true)]);

        // A release build binds no function where it defines a macro, and leaves out only what it alone declares.
        Assert.AreSequenceEqual(["changed"],
            [.. NativeBindingFlavors.Specific(releaseMacros, releaseDeclarations, assertMacros, assertDeclarations, assertEnabled: false)]);
    }

    /// <summary>
    /// The other flavor's compiler arguments drop every command-line definition of <c>USE_ASSERT_CHECKING</c>, in each spelling,
    /// and keep the rest.
    /// </summary>
    [TestMethod]
    public void CommandLineAssertDefinitionsAreRemoved()
        => Assert.AreSequenceEqual(["-DUSE_ASSERT_CHECKING_EXTRA", "-D", "RANDOMIZE_ALLOCATED_MEMORY=1", "/DWIN32", "-isystem", "include"],
            [.. NativeBindingFlavors.WithoutAssertChecking(["-DUSE_ASSERT_CHECKING=1", "-DUSE_ASSERT_CHECKING_EXTRA", "-D", "USE_ASSERT_CHECKING",
                "-D", "RANDOMIZE_ALLOCATED_MEMORY=1", "/DUSE_ASSERT_CHECKING", "/DWIN32", "-isystem", "include"])]);

    /// <summary>
    /// pgrx 0.20.1 binds the helpers 0.19.3 blocklisted for PostgreSQL 15 through 19, and before 16 still leaves the tree
    /// walkers to explicit declarations. PostgreSQL 13 and 14 keep 0.19.3's list.
    /// </summary>
    /// <param name="name">The function.</param>
    /// <param name="major">The PostgreSQL major.</param>
    /// <param name="blocklisted">Whether pgrx blocklists it there.</param>
    [TestMethod]
    [DataRow("MemoryContextSwitchTo", 15, false)]
    [DataRow("MemoryContextSwitchTo", 14, true)]
    [DataRow("heap_getattr", 19, false)]
    [DataRow("TransactionIdPrecedes", 19, false)]
    [DataRow("varsize_any", 16, false)]
    [DataRow("varsize_any", 13, true)]
    [DataRow("expression_tree_walker", 15, true)]
    [DataRow("expression_tree_mutator", 15, true)]
    [DataRow("expression_tree_walker", 16, false)]
    [DataRow("BufferGetPage", 15, false)]
    [DataRow("BufferGetPage", 14, true)]
    [DataRow("errstart", 18, true)]
    [DataRow("IsQueryIdEnabled", 17, true)]
    public void BlocklistFollowsEachPgrxVersion(string name, int major, bool blocklisted)
        => Assert.AreEqual(blocklisted, NativeBindingHeaderRules.IsBlocklistedFunction(name, major));
}

namespace Ankus.Build.Tests;

/// <summary>
/// Verifies that helpers PostgreSQL turned from macros into functions, or back, are wrapped exactly where they are macros.
/// </summary>
[TestClass]
public sealed class NativeBindingHeaderTransitionsTests
{
    /// <summary>
    /// Every wrapped major lacks the function, another supported major declares it, and no major wraps a helper twice.
    /// </summary>
    [TestMethod]
    public void TransitionsWrapOnlyMajorsWithoutTheFunction()
    {
        Dictionary<int, NativeBindingRawCatalog> inventories = Enumerable.Range(13, 7)
            .ToDictionary(static major => major, static major => NativeBindingResources.ReadRawCatalog(major));
        Assert.HasCount(250, NativeBindingHeaderTransitions.All);
        Assert.HasCount(248, NativeBindingHeaderTransitions.All.Select(static transition => transition.Name).Distinct(StringComparer.Ordinal));
        foreach (NativeBindingHeaderTransition transition in NativeBindingHeaderTransitions.All)
        {
            Assert.IsGreaterThanOrEqualTo(13, transition.First, transition.Name);
            Assert.IsLessThanOrEqualTo(19, transition.Last, transition.Name);
            Assert.IsLessThanOrEqualTo(transition.Last, transition.First, transition.Name);
            int[] wrapped = [.. Enumerable.Range(transition.First, transition.Last - transition.First + 1)];
            // A pinned major declares the function only when its pinned release is one a minor release changed.
            Assert.DoesNotContain(major => inventories[major].Functions.ContainsKey(transition.Name) &&
                !DeclaresSince(transition, inventories[major]), wrapped, transition.Name);
            Assert.Contains(major => inventories[major].Functions.ContainsKey(transition.Name), inventories.Keys.Except(wrapped), transition.Name);
        }

        foreach (int major in inventories.Keys)
        {
            IReadOnlyList<NativeBindingHeaderHelper> helpers = NativeBindingHeaderHelpers.Read(major);
            Assert.HasCount(helpers.Count, helpers.Select(static helper => helper.Name).Distinct(StringComparer.Ordinal));
            HashSet<string> requests = [.. NativeBindingHeaderHelpers.Requests(inventories[major]).Select(static request => request.Name)];
            foreach (NativeBindingHeaderTransition transition in NativeBindingHeaderTransitions.Read(major))
            {
                // A release that declares the function, as a later minor release may, calls it rather than a wrapper.
                if (inventories[major].Functions.ContainsKey(transition.Name))
                {
                    Assert.DoesNotContain(transition.Name, requests);
                }
                else
                {
                    Assert.Contains(transition.Name, requests);
                }
            }
        }
    }

    /// <summary>
    /// The tuple descriptor and attribute storage helpers are callable on every major, through wrappers where they are macros.
    /// </summary>
    /// <param name="name">The helper name.</param>
    /// <param name="function">The first major that declares the helper as a function.</param>
    [TestMethod]
    [DataRow("TupleDescAttr", 18)]
    [DataRow("fetch_att", 16)]
    [DataRow("att_isnull", 16)]
    [DataRow("store_att_byval", 16)]
    [DataRow("DatumGetInt32", 16)]
    [DataRow("VARSIZE", 19)]
    public void TupleHelpersAreCallableOnEveryMajor(string name, int function)
    {
        for (int major = 13; major <= 19; major++)
        {
            NativeBindingRawCatalog inventory = NativeBindingResources.ReadRawCatalog(major);
            bool wrapped = NativeBindingHeaderTransitions.Read(major).Any(transition => transition.Name == name);
            Assert.AreEqual(major < function, wrapped, $"{name} on {major}");
            Assert.AreEqual(major >= function, inventory.Functions.ContainsKey(name), $"{name} on {major}");
            NativeHeaderRequest[] requests = [.. NativeBindingHeaderHelpers.Requests(inventory).Where(request => request.Name == name)];
            Assert.AreSequenceEqual(wrapped ? ["ankus_header_" + name] : [], requests.Select(static request => request.NativeName), $"{name} on {major}");
        }
    }

    /// <summary>
    /// The tree walkers and mutators take PostgreSQL 16's typed callbacks on every major, as pgrx 0.20.1 gives them one
    /// signature: before 16 Ankus declares the callback types and wraps the functions, and from 16 it wraps the macros.
    /// </summary>
    /// <param name="major">The PostgreSQL major.</param>
    [TestMethod]
    [DataRow(13)]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(19)]
    public void TreeWalkersAndMutatorsTakeTypedCallbacksOnEveryMajor(int major)
    {
        string[] names = ["expression_tree_walker", "raw_expression_tree_walker", "query_tree_walker", "range_table_walker",
            "range_table_entry_walker", "query_or_expression_tree_walker", "planstate_tree_walker", "expression_tree_mutator",
            "query_tree_mutator", "range_table_mutator", "query_or_expression_tree_mutator"];
        IReadOnlyList<NativeBindingHeaderHelper> helpers = NativeBindingHeaderHelpers.Read(major);
        foreach (string name in names)
        {
            NativeBindingHeaderHelper helper = helpers.Single(value => value.Name == name);
            Assert.AreEqual("ankus_header_" + name, helper.NativeName);
            Assert.Contains(name.EndsWith("mutator", StringComparison.Ordinal) ? "tree_mutator_callback mutator" : "_walker_callback walker", helper.Source!);
            Assert.DoesNotContain(value => value.Name == name, NativeBindingHeaderTransitions.Read(major));
        }

        Assert.AreEqual(major < 16, NativeBindingHeaderHelpers.Source(major).Contains(
            "typedef Node *(*tree_mutator_callback) (Node *node, void *context);", StringComparison.Ordinal));
    }

    /// <summary>
    /// Wrapper bodies pass each parameter to the macro in order, including function pointers, and omit the result of void helpers.
    /// </summary>
    [TestMethod]
    public void TransitionBodiesCallTheMacroWithTheirParameters()
    {
        Assert.AreEqual("return TupleDescAttr(tupdesc, i);", Body("TupleDescAttr", 17));
        Assert.AreEqual("return fetch_att(T, attbyval, attlen);", Body("fetch_att", 15));
        Assert.AreEqual("store_att_byval(T, newdatum, attlen);", Body("store_att_byval", 15));
        Assert.AreEqual("WalSndWakeupProcessRequests();", Body("WalSndWakeupProcessRequests", 15));
        Assert.AreEqual("bool result; HeapKeyTest(tuple, tupdesc, nkeys, keys, result); return result;", Body("HeapKeyTest", 13));
        Assert.AreEqual("PageXLogRecPtrSet(*ptr, lsn);", Body("PageXLogRecPtrSet", 18));
        NativeBindingHeaderHelper helper = NativeBindingHeaderHelpers.Read(17).Single(static value => value.Name == "TupleDescAttr");
        Assert.AreEqual("ankus_header_TupleDescAttr", helper.NativeName);
        Assert.Contains("extern FormData_pg_attribute * ankus_header_TupleDescAttr(TupleDesc tupdesc, int i);", helper.Source!);
        Assert.Contains("#if defined(ANKUS_DEFINE_HEADER_TupleDescAttr)", helper.Source!);
        Assert.DoesNotContain(static value => value.Name == "TupleDescAttr", NativeBindingHeaderHelpers.Read(18));
    }

    private static string Body(string name, int major)
        => NativeBindingHeaderTransitions.Body(NativeBindingHeaderTransitions.Read(major).Single(transition => transition.Name == name));

    // Whether the transition names a minor release of the inventory's major at or before the release it was generated from.
    private static bool DeclaresSince(NativeBindingHeaderTransition transition, NativeBindingRawCatalog inventory)
    {
        string pinned = inventory.ReferenceConstants["PG_VERSION"].Expression.Trim('c', '"');
        Version release = Version.Parse(pinned.Contains('.', StringComparison.Ordinal) ? pinned : pinned + ".0");
        return transition.FunctionSince is not null && transition.FunctionSince.Split(", ").Select(Version.Parse)
            .Any(since => since.Major == release.Major && since <= release);
    }
}

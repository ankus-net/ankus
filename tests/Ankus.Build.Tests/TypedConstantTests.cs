namespace Ankus.Build.Tests;

/// <summary>
/// Checks the typed transaction, multixact and relation-file constants against each major's header values, as pgrx 0.20.1's
/// <c>generated_c_macros</c> test checks its typed constants against the C macros.
/// </summary>
[TestClass]
public sealed class TypedConstantTests
{
    /// <summary>
    /// Each typed constant equals the macro that the major's headers define for it.
    /// </summary>
    /// <param name="major">The PostgreSQL major.</param>
    [TestMethod]
    [DataRow(15)]
    [DataRow(16)]
    [DataRow(17)]
    [DataRow(18)]
    [DataRow(19)]
    public void TypedConstantsMatchTheHeaders(int major)
    {
        IReadOnlyDictionary<string, NativeBindingConstant> constants = NativeBindingResources.ReadRawCatalog(major).ReferenceConstants;
        (string Name, uint Value)[] expected =
        [
            ("InvalidTransactionId", PgTransactionId.Invalid.Value),
            ("BootstrapTransactionId", PgTransactionId.Bootstrap.Value),
            ("FrozenTransactionId", PgTransactionId.Frozen.Value),
            ("FirstNormalTransactionId", PgTransactionId.FirstNormal.Value),
            ("MaxTransactionId", PgTransactionId.Max.Value),
            ("InvalidMultiXactId", PgMultiXactId.Invalid.Value),
            ("FirstMultiXactId", PgMultiXactId.First.Value),
            ("MaxMultiXactId", PgMultiXactId.Max.Value),
            ("InvalidOid", PgOid.Invalid.Value),
        ];
        foreach ((string name, uint value) in expected)
        {
            Assert.AreEqual(value.ToString(System.Globalization.CultureInfo.InvariantCulture), constants[name].Expression, name);
        }

        // PostgreSQL 16 named relation file numbers apart from OIDs; InvalidRelFileNumber is InvalidOid.
        if (major >= 16)
        {
            Assert.AreEqual(PgOid.Invalid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                constants["InvalidRelFileNumber"].Expression);
        }
    }
}

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;

namespace Ankus.Generators.Tests;

/// <summary>
/// Verifies the native readers PostgreSQL's text search types need when an extension declares no base type of its own.
/// </summary>
public sealed partial class PgFunctionGeneratorTests
{
    private const string ArgumentTypeDefinition = "ankus_declared_argument_type(FunctionCallInfo call, int index)";

    /// <summary>
    /// A text search argument reads the type its SQL declaration names, so the bridge defines that reader once, before the
    /// first function that calls it, even with no generated base type.
    /// </summary>
    [TestMethod]
    public void TextSearchArgumentsDefineTheDeclaredTypeReader()
    {
        (Compilation compilation, ImmutableArray<Diagnostic> diagnostics) = Generate("""
            public static class Functions
            {
                [Ankus.PgFunction] public static float Score(Ankus.PgTsVector document, string search)
                    => document.Rank(Ankus.PgTsQuery.FromWebSearchText(search));
                [Ankus.PgFunction] public static bool Matches(Ankus.PgTsVector document, Ankus.PgTsQuery query) => document.Matches(query);
            }
            """);
        AssertAggregateCompilation(compilation, diagnostics);
        string native = ManifestValue(compilation, "Ankus.NativeSource");
        Assert.HasCount(2, native.Split(ArgumentTypeDefinition, StringSplitOptions.None));
        int call = native.IndexOf("ankus_declared_argument_type(fcinfo, ", StringComparison.Ordinal);
        Assert.IsGreaterThan(native.IndexOf(ArgumentTypeDefinition, StringComparison.Ordinal), call);
    }

    /// <summary>
    /// The bridge compiles with every warning an error, so an extension whose functions take no such argument, including
    /// one whose aggregate does, has no unused reader, and one that also declares a base type defines it once.
    /// </summary>
    [TestMethod]
    public void DeclaredTypeReaderIsDefinedOnlyWhereUsed()
    {
        (Compilation plain, ImmutableArray<Diagnostic> plainDiagnostics) = Generate("""
            public static class Functions
            {
                [Ankus.PgFunction] public static int Add(int left, int right) => left + right;
                [Ankus.PgFunction] public static Ankus.PgTsVector Words(string text) => Ankus.PgTsVector.Parse(text);
            }
            """);
        AssertAggregateCompilation(plain, plainDiagnostics);
        Assert.DoesNotContain(ArgumentTypeDefinition, ManifestValue(plain, "Ankus.NativeSource"));

        // An aggregate reads its arguments through its own state path, which needs no declared type.
        (Compilation aggregate, ImmutableArray<Diagnostic> aggregateDiagnostics) = Generate("""
            [Ankus.PgAggregate(InitialCondition = "0")]
            public sealed class CountWords : Ankus.IPgAggregate<int, Ankus.PgTsVector>
            {
                public static int Transition(Ankus.PgAggregateContext context, int state, Ankus.PgTsVector value) => state + value.Count;
            }
            """);
        AssertAggregateCompilation(aggregate, aggregateDiagnostics);
        Assert.DoesNotContain(ArgumentTypeDefinition, ManifestValue(aggregate, "Ankus.NativeSource"));

        (Compilation both, ImmutableArray<Diagnostic> bothDiagnostics) = Generate(VarlenaOwnershipValueSource + """
            public static class Functions
            {
                [Ankus.PgFunction] public static Value Bare(Value value) => value;
                [Ankus.PgFunction] public static int Length(Ankus.PgTsVector document) => document.Count;
            }
            """);
        AssertAggregateCompilation(both, bothDiagnostics);
        Assert.HasCount(2, ManifestValue(both, "Ankus.NativeSource").Split(ArgumentTypeDefinition, StringSplitOptions.None));
    }
}

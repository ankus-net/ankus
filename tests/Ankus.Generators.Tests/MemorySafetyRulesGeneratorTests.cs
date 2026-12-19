using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Ankus.Generators.Tests;

public sealed partial class PgFunctionGeneratorTests
{
    /// <summary>
    /// The test compiler applies C#'s updated memory safety rules, so generated source checked under them is really checked.
    /// </summary>
    [TestMethod]
    public void UpdatedMemorySafetyRulesApplyToTestCompilations()
    {
        Assert.IsEmpty(ProbeErrors(new CSharpParseOptions(LanguageVersion.CSharp14)));
        Assert.Contains("CS9360", ProbeErrors(MemorySafetyRuleOptions.Updated));
    }

    /// <summary>
    /// Generated members with pointers in their signatures are unsafe, every generated body with statements keeps them in an
    /// unsafe block, and no generated type is unsafe, so the source compiles under both memory safety rule sets.
    /// </summary>
    [TestMethod]
    public void GeneratedPointerCodeCompilesUnderBothMemorySafetyRules()
    {
        (Compilation output, ImmutableArray<Diagnostic> diagnostics) = Generate(CallbackTypeSource + """
            public static partial class Functions
            {
                [Ankus.PgNativeCallback(nameof(Handle))]
                private static partial Hook Callback { get; }
                private static long Handle(int first, long second) => second + first;
                public static Hook Read() => Callback;
                [Ankus.PgFunction]
                public static int Add(int left, int right) => left + right;
            }
            """);
        Assert.IsEmpty(diagnostics);
        Assert.IsEmpty(output.GetDiagnostics(context.CancellationToken).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        SyntaxNode[] roots = [.. output.SyntaxTrees.Where(static tree => tree.FilePath.EndsWith("ExtensionDispatchers.g.cs", StringComparison.Ordinal) ||
            tree.FilePath.EndsWith("NativeCallbackProperties.g.cs", StringComparison.Ordinal)).Select(tree => tree.GetRoot(context.CancellationToken))];
        Assert.HasCount(2, roots);
        Assert.IsEmpty(roots.SelectMany(static root => root.DescendantNodes().OfType<TypeDeclarationSyntax>())
            .Where(static type => type.Modifiers.Any(SyntaxKind.UnsafeKeyword)).Select(static type => type.Identifier.Text));
        MemberDeclarationSyntax[] pointers = [.. roots.SelectMany(static root => root.DescendantNodes().OfType<MemberDeclarationSyntax>())
            .Where(static member => member is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax && member.ChildNodes()
                .Where(static child => child is not (BlockSyntax or ArrowExpressionClauseSyntax or AccessorListSyntax or AttributeListSyntax))
                .Any(static child => child.DescendantNodesAndSelf().Any(static node => node is PointerTypeSyntax or FunctionPointerTypeSyntax)))];
        Assert.IsNotEmpty(pointers);
        Assert.IsEmpty(pointers.Where(static member => !member.Modifiers.Any(SyntaxKind.UnsafeKeyword)).Select(static member => member.ToString()));
        BlockSyntax[] bodies = [.. roots.SelectMany(static root => root.DescendantNodes().OfType<BlockSyntax>())
            .Where(static block => block.Parent is BaseMethodDeclarationSyntax or AccessorDeclarationSyntax && block.Statements.Count != 0)];
        Assert.IsNotEmpty(bodies);
        string[] exposed = [.. bodies.Where(static body => body.Statements.Count != 1 || body.Statements[0] is not UnsafeStatementSyntax)
            .Select(static body => body.Parent!.ToString())];
        Assert.IsEmpty(exposed, string.Join(Environment.NewLine, exposed));
        Assert.IsEmpty(roots.SelectMany(static root => root.DescendantNodes().OfType<ArrowExpressionClauseSyntax>())
            .Where(static arrow => arrow.Parent is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or AccessorDeclarationSyntax)
            .Select(static arrow => arrow.Parent!.ToString()));
    }

    /// <summary>
    /// Gets the statements of a generated body from the one unsafe block that holds them under both memory safety rule sets.
    /// </summary>
    /// <param name="body">A generated member body.</param>
    /// <returns>The unsafe block's statements.</returns>
    private static BlockSyntax UnsafeBody(BlockSyntax? body)
        => Assert.IsInstanceOfType<UnsafeStatementSyntax>(Assert.ContainsSingle(Assert.IsInstanceOfType<BlockSyntax>(body).Statements)).Block;

    /// <summary>
    /// Compiles a member that dereferences a pointer in an unsafe member's body, which only the original rules accept.
    /// </summary>
    /// <param name="options">The rules to compile under.</param>
    /// <returns>The compiler's error identifiers.</returns>
    private string[] ProbeErrors(CSharpParseOptions options)
        => [.. CSharpCompilation.Create("MemorySafetyProbe",
            [CSharpSyntaxTree.ParseText("internal static class Probe { internal static unsafe int Read(int* value) => *value; }", options,
                cancellationToken: context.CancellationToken)], s_references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true))
            .GetDiagnostics(context.CancellationToken).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id)];
}

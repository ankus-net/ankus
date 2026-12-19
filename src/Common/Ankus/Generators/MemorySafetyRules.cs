using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ankus.Generators;

/// <summary>
/// Tells which of C#'s memory safety rule sets applies to source and where it has an unsafe context.
/// </summary>
/// <remarks>
/// Under the updated rules, a C# preview in .NET 11, only an <c>unsafe</c> block makes an unsafe context; an <c>unsafe</c>
/// member's body is not one. SDKs through 11.0.101 turn the rules on with the <c>updated-memory-safety-rules</c> feature
/// flag, and later compilers with the <c>MemorySafetyRulesVersion</c> property, which Ankus makes visible to analyzers.
/// </remarks>
internal static class MemorySafetyRules
{
    /// <summary>
    /// The compiler feature flag that turns on the updated rules.
    /// </summary>
    internal const string Feature = "updated-memory-safety-rules";

    /// <summary>
    /// The analyzer option that carries the project's <c>MemorySafetyRulesVersion</c> property.
    /// </summary>
    internal const string VersionOption = "build_property.MemorySafetyRulesVersion";

    /// <summary>
    /// Gets whether a source file compiles under the updated rules.
    /// </summary>
    /// <param name="tree">The source file.</param>
    /// <param name="options">The project's analyzer options.</param>
    /// <returns>Whether only an <c>unsafe</c> block makes an unsafe context in the file.</returns>
    internal static bool AreUpdated(SyntaxTree tree, AnalyzerConfigOptionsProvider options)
        => tree.Options.Features.ContainsKey(Feature) ||
            options.GlobalOptions.TryGetValue(VersionOption, out string? version) &&
            int.TryParse(version, NumberStyles.Integer, CultureInfo.InvariantCulture, out int number) && number >= 2;

    /// <summary>
    /// Gets whether syntax is in a lexical unsafe context.
    /// </summary>
    /// <param name="syntax">The syntax to check.</param>
    /// <param name="updated">Whether the updated rules apply, so that an <c>unsafe</c> member or local function does not count.</param>
    /// <returns>Whether an enclosing <c>unsafe</c> block, or under the original rules an <c>unsafe</c> declaration, contains the syntax.</returns>
    internal static bool InUnsafeContext(SyntaxNode syntax, bool updated)
    {
        foreach (SyntaxNode ancestor in syntax.AncestorsAndSelf())
        {
            if (ancestor is UnsafeStatementSyntax || !updated && IsUnsafeDeclaration(ancestor))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Gets whether syntax is a member or local function declared <c>unsafe</c>.
    /// </summary>
    /// <param name="syntax">The syntax to check.</param>
    /// <returns>Whether the declaration has the <c>unsafe</c> modifier.</returns>
    private static bool IsUnsafeDeclaration(SyntaxNode syntax) => syntax switch
    {
        MemberDeclarationSyntax member => member.Modifiers.Any(SyntaxKind.UnsafeKeyword),
        LocalFunctionStatementSyntax function => function.Modifiers.Any(SyntaxKind.UnsafeKeyword),
        _ => false,
    };
}

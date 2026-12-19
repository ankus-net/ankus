using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace Ankus.Generators;

/// <summary>
/// Gives generated members that use pointers a form that compiles under both of C#'s memory safety rule sets.
/// </summary>
/// <remarks>
/// The original rules let a pointer type appear only in an unsafe context. The updated rules, a C# preview in .NET 11,
/// reject <c>unsafe</c> on a type, make only an <c>unsafe</c> block an unsafe context, require one around pointer operations
/// and calls to members with pointers in their signatures, and require every <c>extern</c> member to be marked. A member
/// marked <c>unsafe</c> whose statements are in an <c>unsafe</c> block satisfies both, so generated code compiles under
/// whichever rules the extension's project uses.
/// </remarks>
internal static class UnsafeMemberShape
{
    private const string Indentation = "    ";

    private static readonly CSharpParseOptions s_options = new(LanguageVersion.CSharp14);

    /// <summary>
    /// Marks members with pointers in their signatures and <c>extern</c> members <c>unsafe</c>, and places each member
    /// body's statements in an <c>unsafe</c> block.
    /// </summary>
    /// <param name="source">Generated source that declares no type <c>unsafe</c>.</param>
    /// <returns>The source with each member in that form, otherwise unchanged.</returns>
    internal static string Apply(string source)
    {
        SourceText text = SourceText.From(source);
        SyntaxNode root = CSharpSyntaxTree.ParseText(text, s_options).GetRoot();
        var insertions = new SortedDictionary<int, StringBuilder>();
        var replacements = new List<TextChange>();
        foreach (MemberDeclarationSyntax member in root.DescendantNodes(static node =>
            node is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax or TypeDeclarationSyntax).OfType<MemberDeclarationSyntax>())
        {
            switch (member)
            {
                case BaseMethodDeclarationSyntax method:
                    if (RequiresUnsafe(method))
                    {
                        MarkUnsafe(method, method.Modifiers, insertions);
                    }

                    if (method.Modifiers.Any(SyntaxKind.AsyncKeyword))
                    {
                        break;
                    }

                    if (method.Body is { } body)
                    {
                        WrapBody(body, text, root, insertions);
                    }
                    else if (method.ExpressionBody is { } arrow && !AwaitsOrYields(arrow))
                    {
                        bool returns = method is not (ConstructorDeclarationSyntax or DestructorDeclarationSyntax) &&
                            method is not MethodDeclarationSyntax { ReturnType: PredefinedTypeSyntax { Keyword.RawKind: (int)SyntaxKind.VoidKeyword } };
                        replacements.Add(WrapExpression(method, arrow, method.SemicolonToken, returns, getter: false, text, root));
                    }

                    break;
                case BasePropertyDeclarationSyntax property:
                    if (HasPointers(property.Type) || property is IndexerDeclarationSyntax indexer && HasPointers(indexer.ParameterList))
                    {
                        MarkUnsafe(property, property.Modifiers, insertions);
                    }

                    if (property is PropertyDeclarationSyntax { ExpressionBody: { } propertyArrow } expressed && !AwaitsOrYields(propertyArrow))
                    {
                        replacements.Add(WrapExpression(property, propertyArrow, expressed.SemicolonToken, returns: true, getter: true, text, root));
                    }
                    else if (property is IndexerDeclarationSyntax { ExpressionBody: { } indexerArrow } indexed && !AwaitsOrYields(indexerArrow))
                    {
                        replacements.Add(WrapExpression(property, indexerArrow, indexed.SemicolonToken, returns: true, getter: true, text, root));
                    }

                    foreach (AccessorDeclarationSyntax accessor in property.AccessorList?.Accessors ?? default)
                    {
                        if (accessor.Body is { } accessorBody)
                        {
                            WrapBody(accessorBody, text, root, insertions);
                        }
                        else if (accessor.ExpressionBody is { } accessorArrow && !AwaitsOrYields(accessorArrow))
                        {
                            replacements.Add(WrapExpression(accessor, accessorArrow, accessor.SemicolonToken,
                                accessor.IsKind(SyntaxKind.GetAccessorDeclaration), getter: false, text, root));
                        }
                    }

                    break;
                case FieldDeclarationSyntax field when HasPointers(field.Declaration.Type):
                    MarkUnsafe(field, field.Modifiers, insertions);
                    break;
            }
        }

        if (insertions.Count == 0 && replacements.Count == 0)
        {
            return source;
        }

        return text.WithChanges(insertions.Select(static insertion => new TextChange(new TextSpan(insertion.Key, 0), insertion.Value.ToString()))
            .Concat(replacements).OrderBy(static change => change.Span.Start).ThenBy(static change => change.Span.Length)).ToString();
    }

    /// <summary>
    /// Adds <c>unsafe</c> to a member's modifiers unless it has it, before <c>extern</c> or after the last modifier.
    /// </summary>
    private static void MarkUnsafe(MemberDeclarationSyntax member, SyntaxTokenList modifiers, SortedDictionary<int, StringBuilder> insertions)
    {
        if (modifiers.Any(SyntaxKind.UnsafeKeyword))
        {
            return;
        }

        SyntaxToken external = modifiers.FirstOrDefault(static modifier => modifier.IsKind(SyntaxKind.ExternKeyword));
        if (external.IsKind(SyntaxKind.ExternKeyword))
        {
            Insert(insertions, external.SpanStart, "unsafe ");
        }
        else if (modifiers.Count != 0)
        {
            Insert(insertions, modifiers.Last().Span.End, " unsafe");
        }
        else
        {
            SyntaxToken first = member.AttributeLists.Count == 0 ? member.GetFirstToken() : member.AttributeLists.Last().GetLastToken().GetNextToken();
            Insert(insertions, first.SpanStart, "unsafe ");
        }
    }

    /// <summary>
    /// Places a body's statements in one <c>unsafe</c> block indented a level deeper.
    /// </summary>
    /// <remarks>
    /// A body that is already one <c>unsafe</c> statement, or that awaits or yields, stays as it is. Lines are indented only
    /// where they start outside a token, so string literals that span lines keep their text.
    /// </remarks>
    private static void WrapBody(BlockSyntax body, SourceText text, SyntaxNode root, SortedDictionary<int, StringBuilder> insertions)
    {
        if (body.Statements.Count == 0 || body.Statements.Count == 1 && body.Statements[0] is UnsafeStatementSyntax || AwaitsOrYields(body))
        {
            return;
        }

        int open = text.Lines.GetLineFromPosition(body.OpenBraceToken.SpanStart).LineNumber;
        int close = text.Lines.GetLineFromPosition(body.CloseBraceToken.SpanStart).LineNumber;
        int first = text.Lines.GetLineFromPosition(body.Statements[0].SpanStart).LineNumber;
        int last = text.Lines.GetLineFromPosition(body.Statements[body.Statements.Count - 1].Span.End).LineNumber;
        if (first <= open || last >= close)
        {
            Insert(insertions, body.OpenBraceToken.Span.End, " unsafe {");
            Insert(insertions, body.CloseBraceToken.SpanStart, "} ");
            return;
        }

        string indentation = LeadingWhitespace(text.Lines[first].ToString());
        Insert(insertions, text.Lines[open + 1].Start, indentation + "unsafe\n" + indentation + "{\n");
        for (int number = open + 1; number < close; number++)
        {
            TextLine line = text.Lines[number];
            if (!string.IsNullOrWhiteSpace(line.ToString()) && !StartsInsideToken(root, line.Start))
            {
                Insert(insertions, line.Start, Indentation);
            }
        }

        Insert(insertions, text.Lines[close].Start, indentation + "}\n");
    }

    /// <summary>
    /// Replaces an expression body with a block body whose statement is in an <c>unsafe</c> block.
    /// </summary>
    /// <param name="owner">The member or accessor whose body this is.</param>
    /// <param name="arrow">The expression body.</param>
    /// <param name="semicolon">The semicolon that ends the expression body.</param>
    /// <param name="returns">Whether the statement returns the expression's value.</param>
    /// <param name="getter">Whether the body belongs to a property or indexer, which receives a <c>get</c> accessor.</param>
    /// <param name="text">The source text.</param>
    /// <param name="root">The source's syntax root.</param>
    /// <returns>The change that replaces the expression body.</returns>
    private static TextChange WrapExpression(SyntaxNode owner, ArrowExpressionClauseSyntax arrow, SyntaxToken semicolon, bool returns, bool getter,
        SourceText text, SyntaxNode root)
    {
        ExpressionSyntax expression = arrow.Expression;
        string statement = returns && expression is not ThrowExpressionSyntax ? "return " : string.Empty;
        TextLine line = text.Lines.GetLineFromPosition(owner.GetFirstToken().SpanStart);
        string indentation = LeadingWhitespace(line.ToString());
        if (line.Start + indentation.Length != owner.GetFirstToken().SpanStart)
        {
            string inline = statement + text.ToString(expression.Span) + "; } }";
            return new TextChange(TextSpan.FromBounds(arrow.SpanStart, semicolon.Span.End),
                getter ? "{ get { unsafe { " + inline + " }" : "{ unsafe { " + inline);
        }

        StringBuilder block = new StringBuilder("\n").Append(indentation).Append("{\n");
        string inner = indentation + Indentation;
        if (getter)
        {
            block.Append(inner).Append("get\n").Append(inner).Append("{\n");
            inner += Indentation;
        }

        block.Append(inner).Append("unsafe\n").Append(inner).Append("{\n").Append(inner).Append(Indentation).Append(statement);
        int start = LeadingWhitespace(text.Lines.GetLineFromPosition(expression.SpanStart).ToString()).Length;
        int shift = inner.Length + Indentation.Length - start;
        int position = expression.SpanStart;
        int last = text.Lines.GetLineFromPosition(expression.Span.End).LineNumber;
        for (int number = text.Lines.GetLineFromPosition(expression.SpanStart).LineNumber + 1; number <= last; number++)
        {
            TextLine continuation = text.Lines[number];
            block.Append(text.ToString(TextSpan.FromBounds(position, continuation.Start)));
            position = continuation.Start;
            if (!StartsInsideToken(root, continuation.Start))
            {
                int existing = LeadingWhitespace(continuation.ToString()).Length;
                block.Append(' ', Math.Max(0, existing + shift));
                position += existing;
            }
        }

        block.Append(text.ToString(TextSpan.FromBounds(position, expression.Span.End))).Append(";\n").Append(inner).Append("}\n");
        if (getter)
        {
            block.Append(indentation).Append(Indentation).Append("}\n");
        }

        block.Append(indentation).Append('}');
        return new TextChange(TextSpan.FromBounds(arrow.ArrowToken.GetPreviousToken().Span.End, semicolon.Span.End), block.ToString());
    }

    /// <summary>
    /// Gets whether a body awaits, including in a lambda or local function it contains, or yields, which an <c>unsafe</c>
    /// block cannot contain.
    /// </summary>
    private static bool AwaitsOrYields(SyntaxNode body)
        => body.DescendantTokens().Any(static token => token.IsKind(SyntaxKind.AwaitKeyword)) ||
            body.DescendantNodes(static node => node is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
                .Any(static node => node is YieldStatementSyntax);

    /// <summary>
    /// Gets the spaces and tabs that begin a line.
    /// </summary>
    private static string LeadingWhitespace(string line) => line.Substring(0, line.Length - line.TrimStart(' ', '\t').Length);

    /// <summary>
    /// Gets whether a line starts within a token, such as a string literal that spans lines, or an interpolated string.
    /// </summary>
    private static bool StartsInsideToken(SyntaxNode root, int position)
    {
        SyntaxToken token = root.FindToken(position);
        return token.Span.Start < position && position < token.Span.End ||
            token.Parent?.AncestorsAndSelf().OfType<InterpolatedStringExpressionSyntax>().Any(value => value.SpanStart < position) == true;
    }

    /// <summary>
    /// Gets whether a type or parameter list names a pointer or function pointer type.
    /// </summary>
    private static bool HasPointers(SyntaxNode node)
        => node.DescendantNodesAndSelf().Any(static candidate => candidate is PointerTypeSyntax or FunctionPointerTypeSyntax);

    /// <summary>
    /// Gets whether a method is extern or has pointers in its parameters or return type.
    /// </summary>
    /// <param name="method">The method, operator or conversion.</param>
    /// <returns>Whether the updated rules require the method to be marked <c>unsafe</c>.</returns>
    private static bool RequiresUnsafe(BaseMethodDeclarationSyntax method)
    {
        TypeSyntax? returns = method switch
        {
            MethodDeclarationSyntax declaration => declaration.ReturnType,
            OperatorDeclarationSyntax declaration => declaration.ReturnType,
            ConversionOperatorDeclarationSyntax declaration => declaration.Type,
            _ => null,
        };
        return method.Modifiers.Any(SyntaxKind.ExternKeyword) || HasPointers(method.ParameterList) || returns is not null && HasPointers(returns);
    }

    /// <summary>
    /// Appends text at a position after any text already inserted there.
    /// </summary>
    private static void Insert(SortedDictionary<int, StringBuilder> insertions, int position, string value)
    {
        if (!insertions.TryGetValue(position, out StringBuilder? builder))
        {
            builder = new StringBuilder();
            insertions.Add(position, builder);
        }

        builder.Append(value);
    }
}

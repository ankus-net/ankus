namespace Ankus.Build.Tests;

/// <summary>
/// Checks the port of pgrx 0.20.1's rustdoc pass over C documentation comments against pgrx's own cases.
/// </summary>
[TestClass]
public sealed class NativeBindingDocumentationTests
{
    /// <summary>
    /// Each comment becomes the rustdoc that pgrx's <c>doc_comments::rustdoc</c> produces.
    /// </summary>
    /// <param name="comment">The comment after bindgen's preprocessing.</param>
    /// <param name="expected">pgrx's result.</param>
    [TestMethod]
    [DataRow(" Error codes.\n\n \\code\n     UErrorCode errorCode = U_ZERO_ERROR;\n     if (U_FAILURE(errorCode)) {\n     }\n \\endcode\n More text.",
        "Error codes.\n\n```text\n     UErrorCode errorCode = U_ZERO_ERROR;\n     if (U_FAILURE(errorCode)) {\n     }\n```\nMore text.")]
    [DataRow(" Usage:\n\n     foo(bar);\n     baz();", "Usage:\n\nfoo(bar);\nbaz();")]
    [DataRow(" ```\n  x = 1;\n ```", "```text\n  x = 1;\n ```")]
    [DataRow("~~~~ rust,ignore\nx\n~~~~", "~~~~text\nx\n~~~~")]
    [DataRow("```c\n  int x;\n```", "```c\n  int x;\n```")]
    [DataRow("@code{.c}\na ```` b\n@endcode", "`````text\na ```` b\n`````")]
    [DataRow("\\code\n  f();", "```text\n  f();\n```")]
    [DataRow("\\codepoint value", "\\codepoint value")]
    [DataRow("\\code f(); \\endcode", "\\code f(); \\endcode")]
    [DataRow("\\code f();\n  g();\n\\endcode", "```text\nf();\n  g();\n```")]
    [DataRow("\t pinit.h --\t\t *\n\t\t\tPOSTGRES initialization. *", "pinit.h --\t\t *\nPOSTGRES initialization. *")]
    [DataRow("line\r\nnext\n", "line\nnext")]
    public void CommentsBecomePgrxRustdoc(string comment, string expected)
        => Assert.AreEqual(expected, NativeBindingDocumentation.Rustdoc(comment));

    /// <summary>
    /// PostgreSQL 15 through 19 use the pass, and 13 and 14 keep pgrx 0.19.3's indentation.
    /// </summary>
    [TestMethod]
    public void OnlyTheZeroTwentyMajorsTrimIndentation()
    {
        Assert.AreEqual("#[doc = \"Function declarations\"]", NativeBindingHeaderCatalog.Documentation("/* Function declarations */", rustdoc: true));
        Assert.AreEqual("#[doc = \" Function declarations\"]", NativeBindingHeaderCatalog.Documentation("/* Function declarations */"));
    }
}

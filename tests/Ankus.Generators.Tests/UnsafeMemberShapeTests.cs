using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Ankus.Generators.Tests;

/// <summary>
/// Verifies the member form that lets generated pointer code compile under both memory safety rule sets.
/// </summary>
/// <param name="context">The test cancellation context.</param>
[TestClass]
public sealed class UnsafeMemberShapeTests(TestContext context)
{
    /// <summary>
    /// Block bodies move into one unsafe block indented a level deeper, and pointer and extern signatures become unsafe.
    /// </summary>
    [TestMethod]
    public void BlockBodiesMoveIntoUnsafeBlocks()
    {
        const string Source = """
            internal static class Native
            {
                private static int* s_value;

                internal static int Read(int* value)
                {
                    int copy = *value;
                    return copy;
                }

                [System.Runtime.InteropServices.DllImport("native")]
                private static extern nint Find(nint target);
            }

            """;
        Assert.AreEqual("""
            internal static class Native
            {
                private static unsafe int* s_value;

                internal static unsafe int Read(int* value)
                {
                    unsafe
                    {
                        int copy = *value;
                        return copy;
                    }
                }

                [System.Runtime.InteropServices.DllImport("native")]
                private static unsafe extern nint Find(nint target);
            }

            """, UnsafeMemberShape.Apply(Source));
        AssertCompilesUnderBothRules(UnsafeMemberShape.Apply(Source));
    }

    /// <summary>
    /// Expression bodies become block bodies that return, throw or evaluate the same expression inside an unsafe block.
    /// </summary>
    [TestMethod]
    public void ExpressionBodiesBecomeUnsafeBlocks()
    {
        const string Source = """
            internal sealed class Values
            {
                private int _value;

                internal static int Read(int* value)
                    => *value +
                        1;

                internal void Store(int value) => _value = value;

                internal int Fail() => throw new System.InvalidOperationException();

                internal int Current => _value;

                internal int this[int index] => _value + index;

                internal int Settable
                {
                    get => _value;
                    set => _value = value;
                }

                internal int Inline { get => _value; }
            }

            """;
        Assert.AreEqual("""
            internal sealed class Values
            {
                private int _value;

                internal static unsafe int Read(int* value)
                {
                    unsafe
                    {
                        return *value +
                            1;
                    }
                }

                internal void Store(int value)
                {
                    unsafe
                    {
                        _value = value;
                    }
                }

                internal int Fail()
                {
                    unsafe
                    {
                        throw new System.InvalidOperationException();
                    }
                }

                internal int Current
                {
                    get
                    {
                        unsafe
                        {
                            return _value;
                        }
                    }
                }

                internal int this[int index]
                {
                    get
                    {
                        unsafe
                        {
                            return _value + index;
                        }
                    }
                }

                internal int Settable
                {
                    get
                    {
                        unsafe
                        {
                            return _value;
                        }
                    }
                    set
                    {
                        unsafe
                        {
                            _value = value;
                        }
                    }
                }

                internal int Inline { get { unsafe { return _value; } } }
            }

            """, UnsafeMemberShape.Apply(Source));
        AssertCompilesUnderBothRules(UnsafeMemberShape.Apply(Source));
    }

    /// <summary>
    /// String literals that span lines keep their text, and bodies that await or yield, which an unsafe block cannot
    /// contain, stay as they are.
    /// </summary>
    [TestMethod]
    public void LiteralsAndAsynchronousBodiesKeepTheirText()
    {
        const string Source = """"
            internal static class Text
            {
                internal static string Read()
                {
                    return """
                        first
                    second
                    """ + $"""
                        {1}
                    """;
                }

                internal static async System.Threading.Tasks.Task Wait()
                {
                    await System.Threading.Tasks.Task.Yield();
                }

                internal static System.Func<System.Threading.Tasks.Task> Later()
                {
                    return async () => await System.Threading.Tasks.Task.Yield();
                }

                internal static System.Collections.Generic.IEnumerable<int> Count()
                {
                    yield return 1;
                }
            }

            """";
        string shaped = UnsafeMemberShape.Apply(Source);
        Assert.AreEqual(""""
            internal static class Text
            {
                internal static string Read()
                {
                    unsafe
                    {
                        return """
                        first
                    second
                    """ + $"""
                        {1}
                    """;
                    }
                }

                internal static async System.Threading.Tasks.Task Wait()
                {
                    await System.Threading.Tasks.Task.Yield();
                }

                internal static System.Func<System.Threading.Tasks.Task> Later()
                {
                    return async () => await System.Threading.Tasks.Task.Yield();
                }

                internal static System.Collections.Generic.IEnumerable<int> Count()
                {
                    yield return 1;
                }
            }

            """", shaped);
        AssertCompilesUnderBothRules(shaped);
    }

    /// <summary>
    /// Shaped source is left as it is by a second pass.
    /// </summary>
    [TestMethod]
    public void ShapingIsIdempotent()
    {
        const string Source = """
            internal static class Native
            {
                internal static int Read(int* value) => *value;

                internal static void Write(int* value)
                {
                    *value = 1;
                }
            }

            """;
        string shaped = UnsafeMemberShape.Apply(Source);
        Assert.AreNotEqual(Source, shaped);
        Assert.AreEqual(shaped, UnsafeMemberShape.Apply(shaped));
    }

    /// <summary>
    /// Requires that source compiles without errors under the original and the updated memory safety rules.
    /// </summary>
    /// <param name="source">The source to compile.</param>
    private void AssertCompilesUnderBothRules(string source)
    {
        AssertCompiles(source, new CSharpParseOptions(LanguageVersion.CSharp14));
        AssertCompiles(source, MemorySafetyRuleOptions.Updated);
    }

    /// <summary>
    /// Requires that source compiles without errors under one rule set.
    /// </summary>
    /// <param name="source">The source to compile.</param>
    /// <param name="options">The parse options that select the rules.</param>
    private void AssertCompiles(string source, CSharpParseOptions options)
    {
        Diagnostic[] errors = [.. CSharpCompilation.Create("ShapeProbe",
            [CSharpSyntaxTree.ParseText(source, options, cancellationToken: context.CancellationToken)], CompilationReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true))
            .GetDiagnostics(context.CancellationToken).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)];
        Assert.IsEmpty(errors, string.Join(Environment.NewLine, errors.Select(static error => error.ToString())));
    }
}

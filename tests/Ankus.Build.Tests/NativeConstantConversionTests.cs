namespace Ankus.Build.Tests;

/// <summary>
/// Checks how bindgen's spellings of macro constants become C# constants.
/// </summary>
[TestClass]
public sealed class NativeConstantConversionTests
{
    /// <summary>
    /// Each representation pgrx's bindings use becomes the matching C# type and literal.
    /// </summary>
    /// <param name="representation">The bindgen representation.</param>
    /// <param name="expression">The bindgen literal.</param>
    /// <param name="type">The expected C# type.</param>
    /// <param name="literal">The expected C# literal.</param>
    [TestMethod]
    [DataRow("u32", "8192", "uint", "8192U")]
    [DataRow("i32", "-1", "int", "-1")]
    [DataRow("Oid", "Oid(1034)", "uint", "1034U")]
    [DataRow("u8", "65u8", "byte", "65")]
    [DataRow("u16", "1", "ushort", "1")]
    [DataRow("i64", "-9223372036854775808", "long", "long.MinValue")]
    [DataRow("usize", "18446744069414584320", "ulong", "18446744069414584320UL")]
    [DataRow("f64", "365.25", "double", "365.25d")]
    [DataRow("&::core::ffi::CStr", "c\"19.0\"", "string", "\"19.0\"")]
    [DataRow("& :: core :: ffi :: CStr", "c\"a\\\"b\\\\c\\n\"", "string", "\"a\\\"b\\\\c\\u000A\"")]
    [DataRow("&str", "\"abc\"", "string", "\"abc\"")]
    public void ConstantsBecomeCSharpLiterals(string representation, string expression, string type, string literal)
    {
        Assert.IsTrue(NativeBindingRecordCSharpConstants.TryConstant(new NativeBindingConstant(representation, expression), out string? actualType,
            out string? actualLiteral));
        Assert.AreEqual(type, actualType);
        Assert.AreEqual(literal, actualLiteral);
    }

    /// <summary>
    /// A value outside its representation, an expression that isn't a plain literal, or an unknown representation is
    /// left out rather than guessed.
    /// </summary>
    /// <param name="representation">The bindgen representation.</param>
    /// <param name="expression">The bindgen literal.</param>
    [TestMethod]
    [DataRow("u8", "256")]
    [DataRow("i32", "1 << 3")]
    [DataRow("f64", "f64::INFINITY")]
    [DataRow("*const u8", "0")]
    [DataRow("&::core::ffi::CStr", "c\"\\xff\"")]
    public void UnrepresentableConstantsAreLeftOut(string representation, string expression)
        => Assert.IsFalse(NativeBindingRecordCSharpConstants.TryConstant(new NativeBindingConstant(representation, expression), out _, out _));
}

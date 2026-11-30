namespace Ankus.Build.Tests;

/// <summary>
/// Checks the source that has the compiler evaluate the PostgreSQL macros bindgen can't, as pgrx 0.20's probe does.
/// </summary>
[TestClass]
public sealed class NativeBindingMacroProbeTests
{
    /// <summary>
    /// Each macro becomes a constant declaration of its own type under its own guard, after the headers, and the line map
    /// names the line each declaration is on, so a compiler error there leaves out only that macro.
    /// </summary>
    [TestMethod]
    public void EachMacroBecomesAGuardedConstantOnItsOwnLine()
    {
        const string Headers = "#include \"postgres.h\"\n#include \"storage/bufmgr.h\"";
        string source = NativeBindingMacroProbe.Source(Headers, ["BT_READ", "ALL_CONNECTION_FAILURE_ERRNOS"], out Dictionary<int, string> lines);
        // StringBuilder ends lines with the platform's newline.
        string[] text = source.ReplaceLineEndings("\n").Split('\n');
        Assert.StartsWith(Headers, source);
        Assert.HasCount(2, lines);
        foreach ((int line, string name) in lines)
        {
            Assert.AreEqual($"static const __typeof__(({name})) ankus_macro_probe_{name} = ({name});", text[line - 1]);
            Assert.AreEqual("#ifdef " + name, text[line - 2]);
            Assert.AreEqual("#endif", text[line]);
        }
    }
}

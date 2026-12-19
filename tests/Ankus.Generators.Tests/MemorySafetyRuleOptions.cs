using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Ankus.Generators.Tests;

/// <summary>
/// Supplies the compiler and analyzer options that turn on C#'s updated memory safety rules.
/// </summary>
internal static class MemorySafetyRuleOptions
{
    /// <summary>
    /// Gets parse options that turn the rules on with the feature flag, as SDKs through 11.0.101 do.
    /// </summary>
    internal static CSharpParseOptions Updated { get; } = new CSharpParseOptions(LanguageVersion.Preview).WithFeatures([new("updated-memory-safety-rules", string.Empty)]);

    /// <summary>
    /// Creates analyzer options that carry a project's <c>MemorySafetyRulesVersion</c> property.
    /// </summary>
    /// <param name="version">The property value.</param>
    /// <returns>Options whose global values contain only that property.</returns>
    internal static AnalyzerConfigOptionsProvider Version(string version) => new VersionOptions(version);

    /// <summary>
    /// Supplies the rules version for every file.
    /// </summary>
    private sealed class VersionOptions(string version) : AnalyzerConfigOptionsProvider
    {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new VersionGlobalOptions(version);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => GlobalOptions;

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => GlobalOptions;
    }

    /// <summary>
    /// Supplies only the rules version property.
    /// </summary>
    private sealed class VersionGlobalOptions(string version) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            value = version;
            return key == "build_property.MemorySafetyRulesVersion";
        }
    }
}

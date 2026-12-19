using Ankus.Testing;

namespace Ankus.IntegrationTests;

public sealed partial class ToolCommandTests
{
    /// <summary>
    /// A pointer dereference in an unsafe member's body, which only the original memory safety rules accept.
    /// </summary>
    private const string MemorySafetyProbe = """
        internal static class MemorySafetyProbe
        {
            internal static unsafe int Read(int* value) => *value;
        }
        """;

    /// <summary>
    /// Raw PostgreSQL access in an unsafe member, which ANKUS129 accepts only under the original rules.
    /// </summary>
    private const string RawAccessProbe = """
        internal static class RawAccessProbe
        {
            internal static unsafe Ankus.PgInternal Create() => Ankus.PgInternal.DangerousCreate(1, Ankus.PgMemoryContext.Current);
        }
        """;

    /// <summary>
    /// Generated consumers, and the code Ankus generates for them, compile under C#'s updated memory safety rules.
    /// </summary>
    /// <param name="backgroundWorker">Whether to create the background-worker template.</param>
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task NewSolutionCompilesUnderUpdatedMemorySafetyRules(bool backgroundWorker)
    {
        CancellationToken token = context.CancellationToken;
        (string output, string project, Dictionary<string, string?> environment) = await CreateMemorySafetyConsumerAsync(
            "UpdatedRules", backgroundWorker, token);
        string probe = Path.Join(Path.GetDirectoryName(project)!, "MemorySafetyProbe.cs");
        string[] build = ["build", project, "-c", "Release", "--no-incremental", "-p:LangVersion=preview",
            "-p:Features=updated-memory-safety-rules"];
        await File.WriteAllTextAsync(probe, MemorySafetyProbe, token);
        ProcessResult rejected = await PackageProcessRunner.RunAsync("dotnet", build, environment, token, workingDirectory: output);
        Assert.AreNotEqual(0, rejected.ExitCode);
        Assert.Contains("error CS9360", rejected.StandardOutput + rejected.StandardError);

        File.Delete(probe);
        ProcessResult accepted = await PackageProcessRunner.RunAsync("dotnet", build, environment, token, workingDirectory: output);
        Assert.AreEqual(0, accepted.ExitCode, accepted.StandardOutput + accepted.StandardError);
    }

    /// <summary>
    /// ANKUS129 requires an unsafe block for raw access in an unsafe member when the feature flag or the
    /// <c>MemorySafetyRulesVersion</c> property turns the updated rules on, and accepts the member otherwise.
    /// </summary>
    [TestMethod]
    public async Task RawAccessFollowsTheProjectMemorySafetyRules()
    {
        CancellationToken token = context.CancellationToken;
        (string output, string project, Dictionary<string, string?> environment) = await CreateMemorySafetyConsumerAsync(
            "RawAccessRules", backgroundWorker: false, token);
        await File.WriteAllTextAsync(Path.Join(Path.GetDirectoryName(project)!, "RawAccessProbe.cs"), RawAccessProbe, token);
        string[] build = ["build", project, "-c", "Release", "--no-incremental"];
        ProcessResult flag = await PackageProcessRunner.RunAsync("dotnet",
            [.. build, "-p:LangVersion=preview", "-p:Features=updated-memory-safety-rules"], environment, token, workingDirectory: output);
        Assert.AreNotEqual(0, flag.ExitCode);
        Assert.Contains("error ANKUS129", flag.StandardOutput + flag.StandardError);

        ProcessResult property = await PackageProcessRunner.RunAsync("dotnet", [.. build, "-p:MemorySafetyRulesVersion=2"], environment, token,
            workingDirectory: output);
        Assert.AreNotEqual(0, property.ExitCode);
        Assert.Contains("error ANKUS129", property.StandardOutput + property.StandardError);

        ProcessResult original = await PackageProcessRunner.RunAsync("dotnet", build, environment, token, workingDirectory: output);
        Assert.AreEqual(0, original.ExitCode, original.StandardOutput + original.StandardError);
    }

    /// <summary>
    /// Creates a consumer solution for the extensions' target framework, so a net11.0 run compiles it with .NET 11.
    /// </summary>
    /// <param name="name">The extension name.</param>
    /// <param name="backgroundWorker">Whether to create the background-worker template.</param>
    /// <param name="token">Cancels creation.</param>
    /// <returns>The solution directory, the extension project and the build environment.</returns>
    private async Task<(string Output, string Project, Dictionary<string, string?> Environment)> CreateMemorySafetyConsumerAsync(
        string name, bool backgroundWorker, CancellationToken token)
    {
        string output = Path.Join(CreateDirectory(), "memory safety solution");
        string[] creation = ["new", name, "--output", output, "--framework", IntegrationEnvironment.ExtensionTargetFramework,
            .. backgroundWorker ? ["--background-worker"] : Array.Empty<string>()];
        (await InvokeAsync(creation, token)).EnsureSuccess(s_tool, creation);
        Dictionary<string, string?> environment = new(s_environment)
        {
            ["AnkusPostgresMajor"] = MajorText(),
            ["AnkusPgConfigPath"] = s_installation.PgConfigPath,
        };
        return (output, Path.Join(output, "src", name, name + ".csproj"), environment);
    }
}

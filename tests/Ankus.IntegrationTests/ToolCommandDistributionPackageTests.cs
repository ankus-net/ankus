using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Xml.Linq;
using Ankus.Testing;

namespace Ankus.IntegrationTests;

public sealed partial class ToolCommandTests
{
    /// <summary>
    /// On Linux, <c>ankus package</c> builds the RPM with its PGDG defaults and the DEB with the fields the project replaces,
    /// as pgrx's <c>packaging</c> example does, and <c>--no-distrib-packages</c> stages the files only.
    /// </summary>
    [TestMethod]
    [OSCondition(OperatingSystems.Linux)]
    public async Task PackageBuildsTheRpmAndDebTheProjectEnables()
    {
        CancellationToken token = context.CancellationToken;
        string sample = Path.Join(IntegrationEnvironment.RepositoryRoot, "samples", "Ankus.Examples.Packaging");
        string directory = CreateDirectory();
        XDocument project = XDocument.Load(Path.Join(sample, "Ankus.Examples.Packaging.csproj"));
        project.Root!.Element("Import")!.SetAttributeValue("Project", Path.Join(IntegrationEnvironment.RepositoryRoot, "src", "Ankus.Sdk", "Ankus.Sdk.targets"));
        string projectPath = Path.Join(directory, "Ankus.Examples.Packaging.csproj");
        project.Save(projectPath);
        File.Copy(Path.Join(sample, "Packaging.cs"), Path.Join(directory, "Packaging.cs"));
        string major = MajorText();
        string output = CreateDirectory();
        ProcessResult packaged = await InvokeAsync(["package", "--home", s_home, "--pg", major, "--project", projectPath, "--output", output], token);
        Assert.AreEqual(0, packaged.ExitCode, packaged.StandardOutput + packaged.StandardError);
        bool arm = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        string rpm = Path.Join(output, $"ankus_packaging_{major}-1.0.0-1.{(arm ? "aarch64" : "x86_64")}.rpm");
        string deb = Path.Join(output, $"postgresql-{major}-ankus-packaging_1.0.0_{(arm ? "arm64" : "amd64")}.deb");
        Assert.IsTrue(File.Exists(rpm), packaged.StandardOutput);
        Assert.IsTrue(File.Exists(deb), packaged.StandardOutput);
        if (Find("dpkg-deb") is string dpkg)
        {
            string info = Run(dpkg, ["--info", deb]);
            Assert.Contains("Description: This is a Debian package!", info);
            Assert.Contains($"Depends: postgresql-{major}, postgresql-{major}-postgis-3", info);
            Assert.Contains("Maintainer: Ankus Examples <examples@ankus.net>", info);
            string contents = Run(dpkg, ["--contents", deb]);
            Assert.Contains($"./usr/lib/postgresql/{major}/lib/", contents);
            Assert.Contains($"./usr/share/postgresql/{major}/extension/ankus_packaging.control", contents);
            Assert.Contains($"./usr/share/postgresql/{major}/extension/ankus_packaging--1.0.0.sql", contents);
        }

        if (Find("rpm") is string rpmTool)
        {
            Assert.Contains("digests OK", Run(rpmTool, ["--checksig", "--nosignature", rpm]));
            Assert.Contains($"postgresql{major}-server", Run(rpmTool, ["-qp", "--requires", rpm]));
            Assert.AreEqual("MIT|An extension that ankus package turns into RPM and DEB packages.",
                Run(rpmTool, ["-qp", "--queryformat", "%{LICENSE}|%{SUMMARY}", rpm]));
            string files = Run(rpmTool, ["-qp", "--list", rpm]);
            Assert.Contains($"/usr/pgsql-{major}/lib/", files);
            Assert.Contains($"/usr/pgsql-{major}/share/extension/ankus_packaging.control", files);
        }

        string staged = CreateDirectory();
        ProcessResult stagedOnly = await InvokeAsync(["package", "--home", s_home, "--pg", major, "--project", projectPath, "--output", staged,
            "--no-distrib-packages"], token);
        Assert.AreEqual(0, stagedOnly.ExitCode, stagedOnly.StandardOutput + stagedOnly.StandardError);
        Assert.IsEmpty(Directory.GetFiles(staged, "*.rpm").Concat(Directory.GetFiles(staged, "*.deb")));
    }

    private static string? Find(string tool)
        => (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator)
            .Select(directory => Path.Join(directory, tool)).FirstOrDefault(File.Exists);

    private static string Run(string tool, string[] arguments)
    {
        var start = new ProcessStartInfo(tool) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        string output = process.StandardOutput.ReadToEnd();
        string errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.AreEqual(0, process.ExitCode, output + errors);
        return output.Trim();
    }
}

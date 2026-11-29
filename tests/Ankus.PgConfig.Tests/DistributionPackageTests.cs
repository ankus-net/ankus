using System.Diagnostics;
using Ankus.Tool;

namespace Ankus.PgConfig.Tests;

/// <summary>
/// Writes DEB and RPM packages and reads them back with <c>dpkg-deb</c> and <c>rpm</c>, as pgrx's packaging tests do.
/// </summary>
[TestClass]
public sealed class DistributionPackageTests
{
    /// <summary>
    /// <c>dpkg-deb</c> reads the package's control fields and lists its files with their modes.
    /// </summary>
    [TestMethod]
    public void DebPackagesReadBackWithDpkg()
    {
        string? dpkg = Find("dpkg-deb");
        if (dpkg is null)
        {
            Assert.Inconclusive("dpkg-deb is not installed.");
        }

        string directory = Directory.CreateTempSubdirectory("ankus-deb-").FullName;
        try
        {
            string path = Path.Join(directory, "postgresql-17-my-ext_1.0.0_amd64.deb");
            DebPackageWriter.Write(Package(directory, "postgresql-17-my-ext", "amd64", 0x1A4,
                "/usr/lib/postgresql/17/lib/my_ext.so", "/usr/share/postgresql/17/extension"), path);
            string info = Run(dpkg, ["--info", path]);
            Assert.Contains("Package: postgresql-17-my-ext", info);
            Assert.Contains("Version: 1.0.0", info);
            Assert.Contains("Depends: postgresql-17", info);
            Assert.Contains(" My extension.", info);
            Assert.Contains("postinst", info);
            string contents = Run(dpkg, ["--contents", path]);
            Assert.Contains("-rw-r--r-- root/root", contents);
            Assert.Contains("./usr/lib/postgresql/17/lib/my_ext.so", contents);
            Assert.Contains("./usr/share/postgresql/17/extension/my_ext.control", contents);
            string extracted = Path.Join(directory, "root");
            _ = Run(dpkg, ["--extract", path, extracted]);
            Assert.AreEqual("library", File.ReadAllText(Path.Join(extracted, "usr", "lib", "postgresql", "17", "lib", "my_ext.so")));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    /// <summary>
    /// <c>rpm</c> verifies the package's digests, reads its tags and dependencies, and lists its files with their digests.
    /// </summary>
    [TestMethod]
    public void RpmPackagesReadBackWithRpm()
    {
        string? rpm = Find("rpm");
        if (rpm is null)
        {
            Assert.Inconclusive("rpm is not installed.");
        }

        string directory = Directory.CreateTempSubdirectory("ankus-rpm-").FullName;
        try
        {
            string path = Path.Join(directory, "my_ext_17-1.0.0-1.x86_64.rpm");
            RpmPackageWriter.Write(Package(directory, "my_ext_17", "x86_64", 0x1ED, "/usr/pgsql-17/lib/my_ext.so", "/usr/pgsql-17/share/extension"), path);
            string checks = Run(rpm, ["--checksig", "--nosignature", path]);
            Assert.Contains("digests OK", checks);
            Assert.AreEqual("my_ext_17|1.0.0|1|x86_64|PostgreSQL|My extension.",
                Run(rpm, ["-qp", "--queryformat", "%{NAME}|%{VERSION}|%{RELEASE}|%{ARCH}|%{LICENSE}|%{SUMMARY}", path]));
            string requires = Run(rpm, ["-qp", "--requires", path]);
            Assert.Contains("postgresql17-server", requires);
            Assert.Contains("rpmlib(FileDigests) <= 4.6.0-1", requires);
            Assert.Contains("my_ext_17 = 1.0.0-1", Run(rpm, ["-qp", "--provides", path]));
            string files = Run(rpm, ["-qp", "--dump", path]);
            Assert.Contains("/usr/pgsql-17/lib/my_ext.so 7 0 ", files);
            Assert.Contains("0100755 root root", files);
            Assert.Contains("/usr/pgsql-17/share/extension/my_ext.control", files);
            Assert.Contains("echo installed", Run(rpm, ["-qp", "--scripts", path]));
            // Installing needs root to change the root directory, so the payload is extracted as rpm2cpio reads it.
            if (Find("rpm2cpio") is string rpm2cpio && Find("cpio") is string cpio)
            {
                string root = Path.Join(directory, "root");
                Directory.CreateDirectory(root);
                _ = Run("/bin/sh", ["-c", $"cd '{root}' && '{rpm2cpio}' '{path}' | '{cpio}' -idm --quiet"]);
                Assert.AreEqual("library", File.ReadAllText(Path.Join(root, "usr", "pgsql-17", "lib", "my_ext.so")));
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static DistributionPackage Package(string directory, string name, string architecture, int libraryMode, string library, string extension)
    {
        string libraryFile = Path.Join(directory, "my_ext.so");
        string control = Path.Join(directory, "my_ext.control");
        File.WriteAllText(libraryFile, "library");
        File.WriteAllText(control, "default_version = '1.0.0'\n");
        return new DistributionPackage(name, "1.0.0", architecture, "My extension.\nIt does things.", "PostgreSQL", "Jane Doe <jane@example.com>",
            [name.Contains('-', StringComparison.Ordinal) ? "postgresql-17" : "postgresql17-server"], [], [], [],
            [new DistributionPackageFile(libraryFile, library, libraryMode), new DistributionPackageFile(control, extension + "/my_ext.control", 0x1A4)],
            new Dictionary<string, string> { ["postinst"] = "#!/bin/sh\necho installed\n" });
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

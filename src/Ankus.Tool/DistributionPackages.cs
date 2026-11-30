using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Ankus.PgConfig;

namespace Ankus.Tool;

/// <summary>
/// Builds the RPM and DEB packages a project asks for after <c>ankus package</c> stages its files, as
/// <c>cargo pgrx package</c> does for <c>[package.metadata.rpm]</c> and <c>[package.metadata.deb]</c>. The defaults follow the
/// PGDG RPMs and the Debian and PGDG debs.
/// </summary>
internal static partial class DistributionPackages
{
    private static readonly string[] s_keys = ["Name", "Version", "Arch", "Description", "License", "Maintainer", "Depends", "Conflicts", "Provides", "Replaces"];

    /// <summary>
    /// Builds the packages the project enables with <c>AnkusRpmPackage</c> and <c>AnkusDebPackage</c>.
    /// </summary>
    /// <param name="project">The extension project.</param>
    /// <param name="configuration">The build configuration.</param>
    /// <param name="properties">Global properties for evaluating the project.</param>
    /// <param name="installation">The PostgreSQL installation the files were staged for.</param>
    /// <param name="publication">The publish directory.</param>
    /// <param name="root">The package root the files were staged under.</param>
    /// <param name="token">Cancels evaluation.</param>
    /// <returns>The package files written.</returns>
    internal static async Task<IReadOnlyList<string>> BuildAsync(string project, string configuration, IReadOnlyDictionary<string, string> properties,
        PostgresInstallation installation, string publication, string root, CancellationToken token)
    {
        string[] kinds = ["Rpm", "Deb"];
        string[] names = [.. kinds.Select(static kind => "Ankus" + kind + "Package"), .. kinds.SelectMany(kind => s_keys.Select(key => "Ankus" + kind + key)),
            "AnkusExtensionName", "TargetName", "AnkusExtensionVersion", "Version", "Description", "PackageLicenseExpression", "Authors", "MSBuildProjectDirectory"];
        string[] items = [.. kinds.SelectMany(static kind => new[] { "Ankus" + kind + "File", "Ankus" + kind + "Directory", "Ankus" + kind + "Script" })];
        using JsonDocument evaluation = await EvaluateAsync(project, configuration, properties, names, items, token);
        JsonElement values = evaluation.RootElement.GetProperty("Properties");
        string Value(string name) => values.GetProperty(name).GetString() ?? string.Empty;
        List<string> written = [];
        foreach (string kind in kinds)
        {
            if (!string.Equals(Value("Ankus" + kind + "Package"), "true", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!OperatingSystem.IsLinux())
            {
                throw new PlatformNotSupportedException("RPM and DEB packages are built only on Linux.");
            }

            bool rpm = kind == "Rpm";
            PublishedExtension manifest = PublishedExtension.Read(publication);
            string extension = Value("AnkusExtensionName").Length != 0 ? Value("AnkusExtensionName") : Value("TargetName").ToLowerInvariant().Replace('.', '_');
            string directory = Value("MSBuildProjectDirectory");
            string major = installation.Version.Major.ToString(CultureInfo.InvariantCulture);
            string runtime = installation.TargetInfo?.RuntimeIdentifier ?? RuntimeInformation.RuntimeIdentifier;
            bool arm = runtime.EndsWith("arm64", StringComparison.Ordinal);
            var variables = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["NAME"] = extension,
                ["DEB_NAME"] = extension.ToLowerInvariant().Replace('_', '-'),
                ["LIB_FILE"] = manifest.Library,
                ["VERSION"] = (Value("AnkusExtensionVersion").Length != 0 ? Value("AnkusExtensionVersion") : Value("Version")).Replace('-', '~'),
                ["DESCRIPTION"] = Value("Description"),
                ["LICENSE"] = Value("PackageLicenseExpression"),
                ["MAINTAINER"] = Value("Authors").Split([';', ','], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty,
                ["PG_MAJOR_VERSION"] = major,
                ["ARCH"] = rpm ? arm ? "aarch64" : "x86_64" : arm ? "arm64" : "amd64",
                ["BUILD_BASE_PATH"] = Path.GetFullPath(root),
                ["PG_PKGLIBDIR"] = installation.LibraryDirectory,
                ["PG_SHAREDIR"] = installation.SharedDirectory,
                ["MANIFEST_DIR"] = directory,
                ["WORKSPACE_ROOT"] = await WorkspaceRootAsync(directory, token),
            };
            string Setting(string key, string fallback)
                => Expand(Value("Ankus" + kind + key) is { Length: > 0 } explicitValue ? explicitValue : fallback, variables);
            string[] List(string key, string[] fallback)
                => Value("Ankus" + kind + key) is { Length: > 0 } explicitValue
                    ? [.. explicitValue.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Select(item => Expand(item, variables))]
                    : [.. fallback.Select(item => Expand(item, variables))];

            string name = Setting("Name", rpm ? "${NAME}_${PG_MAJOR_VERSION}" : "postgresql-${PG_MAJOR_VERSION}-${DEB_NAME}");
            string version = Setting("Version", "${VERSION}");
            string architecture = Setting("Arch", "${ARCH}");
            string description = Required(Setting("Description", "${DESCRIPTION}"), kind, "Description", "Description");
            string license = Required(Setting("License", "${LICENSE}"), kind, "License", "PackageLicenseExpression");
            string maintainer = Required(Setting("Maintainer", "${MAINTAINER}"), kind, "Maintainer", "Authors");
            List<DistributionPackageFile> files = [];
            JsonElement fileItems = evaluation.RootElement.GetProperty("Items").GetProperty("Ankus" + kind + "File");
            JsonElement directoryItems = evaluation.RootElement.GetProperty("Items").GetProperty("Ankus" + kind + "Directory");
            if (fileItems.GetArrayLength() == 0)
            {
                files.Add(new DistributionPackageFile(Expand("${BUILD_BASE_PATH}/${PG_PKGLIBDIR}/${LIB_FILE}", variables),
                    Expand(rpm ? "/usr/pgsql-${PG_MAJOR_VERSION}/lib/${LIB_FILE}" : "/usr/lib/postgresql/${PG_MAJOR_VERSION}/lib/${LIB_FILE}", variables),
                    rpm ? 0x1ED : 0x1A4));
            }

            foreach (JsonElement item in fileItems.EnumerateArray())
            {
                files.Add(new DistributionPackageFile(Source(Expand(item.GetProperty("Identity").GetString()!, variables), directory),
                    Expand(Metadata(item, "Destination"), variables), Convert.ToInt32(Metadata(item, "Mode"), 8)));
            }

            (string Source, string Destination)[] directories = directoryItems.GetArrayLength() == 0
                ? [(Expand("${BUILD_BASE_PATH}/${PG_SHAREDIR}/extension/", variables),
                    Expand(rpm ? "/usr/pgsql-${PG_MAJOR_VERSION}/share/extension/" : "/usr/share/postgresql/${PG_MAJOR_VERSION}/extension/", variables))]
                : [.. directoryItems.EnumerateArray().Select(item => (Source(Expand(item.GetProperty("Identity").GetString()!, variables), directory),
                    Expand(Metadata(item, "Destination"), variables)))];
            foreach ((string source, string destination) in directories)
            {
                foreach (string path in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
                {
                    files.Add(new DistributionPackageFile(path, destination.TrimEnd('/') + "/" + Path.GetRelativePath(source, path).Replace('\\', '/'), 0x1A4));
                }
            }

            var scripts = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (JsonElement item in evaluation.RootElement.GetProperty("Items").GetProperty("Ankus" + kind + "Script").EnumerateArray())
            {
                string script = Metadata(item, "Kind");
                if (script is not ("preinst" or "postinst" or "prerm" or "postrm"))
                {
                    throw new InvalidOperationException($"Ankus{kind}Script needs Kind set to preinst, postinst, prerm or postrm, not '{script}'.");
                }

                scripts[script] = await File.ReadAllTextAsync(Source(Expand(item.GetProperty("Identity").GetString()!, variables), directory), token);
            }

            var package = new DistributionPackage(name, version, architecture, description, license, maintainer,
                List("Depends", [rpm ? "postgresql${PG_MAJOR_VERSION}-server" : "postgresql-${PG_MAJOR_VERSION}"]), List("Conflicts", []),
                List("Provides", []), List("Replaces", []), files, scripts);
            string output = Path.Join(root, rpm ? $"{name}-{version}-1.{architecture}.rpm" : $"{name}_{version}_{architecture}.deb");
            if (rpm)
            {
                RpmPackageWriter.Write(package, output);
            }
            else
            {
                DebPackageWriter.Write(package, output);
            }

            written.Add(output);
        }

        return written;
    }

    /// <summary>
    /// Replaces each <c>${NAME}</c> with its value; an unknown name is an error, since these aren't environment variables.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <param name="variables">The variables.</param>
    /// <returns>The expanded text.</returns>
    internal static string Expand(string text, IReadOnlyDictionary<string, string> variables)
        => Variable().Replace(text, match => variables.TryGetValue(match.Groups[1].Value, out string? value)
            ? value : throw new InvalidOperationException($"Unknown package variable ${{{match.Groups[1].Value}}} in '{text}'."));

    private static string Required(string value, string kind, string key, string property)
        => value.Length != 0 ? value : throw new InvalidOperationException(
            $"The {kind.ToUpperInvariant()} package needs a {key.ToLowerInvariant()}: set {property} in the project, or Ankus{kind}{key}.");

    // A relative source resolves against the project's directory, as Cargo resolves paths in a manifest.
    private static string Source(string path, string project) => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Join(project, path));

    private static string Metadata(JsonElement item, string name)
        => item.TryGetProperty(name, out JsonElement value) && value.GetString() is { Length: > 0 } text
            ? text : throw new InvalidOperationException($"The package item '{item.GetProperty("Identity").GetString()}' needs {name} metadata.");

    private static async Task<string> WorkspaceRootAsync(string directory, CancellationToken token)
    {
        using var output = new MemoryStream();
        int code = await ToolProcess.RunAsync("git", ["-C", directory, "rev-parse", "--show-toplevel"], token, outputStream: output);
        return code == 0 ? Path.GetFullPath(Encoding.UTF8.GetString(output.ToArray()).Trim()) : directory;
    }

    private static async Task<JsonDocument> EvaluateAsync(string project, string configuration, IReadOnlyDictionary<string, string> properties,
        string[] names, string[] items, CancellationToken token)
    {
        using var output = new MemoryStream();
        List<string> arguments = ["msbuild", project, "-nologo", "-verbosity:quiet", "-getProperty:" + string.Join(',', names),
            "-getItem:" + string.Join(',', items), "-p:Configuration=" + ExtensionBuilder.EscapeProperty(configuration),
            .. properties.Select(static pair => "-p:" + pair.Key + "=" + ExtensionBuilder.EscapeProperty(pair.Value))];
        int code = await ToolProcess.RunAsync("dotnet", arguments, token, outputStream: output);
        if (code != 0)
        {
            Console.Error.Write(Encoding.UTF8.GetString(output.ToArray()));
            throw new InvalidOperationException($"Project evaluation failed ({code}).");
        }

        return JsonDocument.Parse(output.ToArray());
    }

    [GeneratedRegex(@"\$\{([A-Z_]+)\}")]
    private static partial Regex Variable();
}

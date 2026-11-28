using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;

namespace Chetah.Packaging.Tests;

[CollectionDefinition(Name)]
public sealed class PackagesCollection : ICollectionFixture<PackageFeed>
{
    public const string Name = "packages";
}

/// <summary>A local NuGet feed holding the Chetah packages, and the <c>chetah</c> tool installed from
/// it. The packages are packed once per run, or taken from <c>CHETAH_PACKAGE_FEED</c> (CI tests the
/// exact files it uploads). Everything a consumer restores goes through <see cref="ConfigFile"/>:
/// <c>Chetah.*</c> from the local feed only, everything else from nuget.org.</summary>
public sealed class PackageFeed : IAsyncLifetime
{
    public static readonly string RepositoryRoot = FindRepositoryRoot();

    private readonly string _work = Path.Combine(Path.GetTempPath(), "chetah-packaging-" + Guid.NewGuid().ToString("N"));

    /// <summary>The one version every Chetah package carries.</summary>
    public string Version { get; } =
        XDocument.Load(Path.Combine(RepositoryRoot, "Directory.Build.props")).Descendants("Version").Single().Value;

    public string Feed { get; private set; } = "";

    /// <summary>Lives in the work directory, so every consumer created under it picks it up.</summary>
    public string ConfigFile => Path.Combine(_work, "nuget.config");

    /// <summary>The installed tool's shim, the same launcher <c>dotnet tool install --global</c> puts on PATH.</summary>
    public string Tool => Path.Combine(_work, "tool", OperatingSystem.IsWindows() ? "chetah.exe" : "chetah");

    /// <summary>Third-party packages stay cached between runs; Chetah's are removed so a consumer can
    /// only resolve the ones in <see cref="Feed"/>.</summary>
    private static string Packages => Path.Combine(RepositoryRoot, "artifacts", "packaging-nuget");

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_work);
        Directory.CreateDirectory(Packages);
        foreach (var cached in Directory.EnumerateDirectories(Packages, "chetah.*"))
            Directory.Delete(cached, recursive: true);

        var prebuilt = Environment.GetEnvironmentVariable("CHETAH_PACKAGE_FEED");
        if (string.IsNullOrEmpty(prebuilt))
        {
            Feed = Path.Combine(_work, "feed");
            // A separate artifacts path keeps this Release build out of the obj/ folders the other
            // test assemblies build into at the same time.
            await RunOkAsync("dotnet", RepositoryRoot, null,
                "pack", Path.Combine(RepositoryRoot, "Chetah.slnx"), "-c", "Release", "-o", Feed,
                "--artifacts-path", Path.Combine(_work, "build"), "--nologo");
        }
        else
        {
            Feed = Path.GetFullPath(prebuilt);
        }

        File.WriteAllText(ConfigFile, $"""
            <?xml version="1.0" encoding="utf-8"?>
            <configuration>
              <packageSources>
                <clear />
                <add key="chetah-local" value="{Feed}" />
                <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
              </packageSources>
              <packageSourceMapping>
                <packageSource key="chetah-local"><package pattern="Chetah.*" /></packageSource>
                <packageSource key="nuget.org"><package pattern="*" /></packageSource>
              </packageSourceMapping>
            </configuration>
            """);

        await RunOkAsync("dotnet", _work, null,
            "tool", "install", "Chetah.Cli", "--version", Version,
            "--tool-path", Path.Combine(_work, "tool"), "--configfile", ConfigFile);
    }

    public Task DisposeAsync()
    {
        try
        {
            Directory.Delete(_work, recursive: true);
        }
        catch (IOException)
        {
            // A leftover temp folder is harmless; a failed cleanup must not fail the run.
        }

        return Task.CompletedTask;
    }

    public string Package(string id, string extension = "nupkg") => Path.Combine(Feed, $"{id}.{Version}.{extension}");

    public XElement Nuspec(string id)
    {
        using var archive = ZipFile.OpenRead(Package(id));
        using var stream = archive.GetEntry($"{id}.nuspec")!.Open();
        return XDocument.Load(stream).Root!;
    }

    public IReadOnlyList<string> Entries(string id)
    {
        using var archive = ZipFile.OpenRead(Package(id));
        return archive.Entries.Select(entry => entry.FullName).ToList();
    }

    public string ReadEntry(string id, string entry)
    {
        using var archive = ZipFile.OpenRead(Package(id));
        using var reader = new StreamReader(archive.GetEntry(entry)!.Open());
        return reader.ReadToEnd();
    }

    /// <summary>An empty project folder under the work directory (so it uses <see cref="ConfigFile"/>
    /// and nothing from the repository).</summary>
    public string NewConsumer(string name)
    {
        var directory = Path.Combine(_work, "consumers", name);
        Directory.CreateDirectory(directory);
        return directory;
    }

    public async Task<(int Exit, string Output)> RunAsync(
        string file, string workingDirectory, string? connectionString, params string[] args)
    {
        var start = new ProcessStartInfo(file)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args)
            start.ArgumentList.Add(arg);

        start.Environment["NUGET_PACKAGES"] = Packages;
        start.Environment["DOTNET_NOLOGO"] = "1";
        // A reused MSBuild node outlives the command and keeps its redirected output open, so
        // ReadToEndAsync would never finish.
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        // The tool's shim (apphost) finds the runtime through DOTNET_ROOT or the machine's registered
        // install location; point it at the runtime running these tests, as a user's shell profile would.
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_ROOT")))
            start.Environment["DOTNET_ROOT"] = DotnetRoot();
        if (connectionString is null)
            start.Environment.Remove("CHETAH_CONNECTION_STRING");
        else
            start.Environment["CHETAH_CONNECTION_STRING"] = connectionString;

        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await output + await error);
    }

    public async Task<string> RunOkAsync(
        string file, string workingDirectory, string? connectionString, params string[] args)
    {
        var (exit, output) = await RunAsync(file, workingDirectory, connectionString, args);
        Assert.True(exit == 0, $"{Path.GetFileName(file)} {string.Join(' ', args)} exited {exit}:\n{output}");
        return output;
    }

    /// <summary>typeof(object) lives in &lt;root&gt;/shared/Microsoft.NETCore.App/&lt;version&gt;/.</summary>
    private static string DotnetRoot() =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(typeof(object).Assembly.Location)!, "..", "..", ".."));

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Chetah.slnx")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Chetah.slnx not found above the test output.");
    }
}

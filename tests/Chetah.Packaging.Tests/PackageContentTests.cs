using System.Xml.Linq;

namespace Chetah.Packaging.Tests;

/// <summary>What NuGet sees in each .nupkg: identity, metadata, dependencies and payload.</summary>
[Collection(PackagesCollection.Name)]
public sealed class PackageContentTests(PackageFeed feed)
{
    [Theory]
    [InlineData("Chetah.Core")]
    [InlineData("Chetah.Postgres")]
    [InlineData("Chetah.Sqlite")]
    [InlineData("Chetah.Cli")]
    public void Every_package_has_the_central_version_metadata_readme_and_symbols(string id)
    {
        var nuspec = feed.Nuspec(id);

        Assert.Equal(id, Element(nuspec, "id"));
        Assert.Equal(feed.Version, Element(nuspec, "version"));
        Assert.False(string.IsNullOrWhiteSpace(Element(nuspec, "authors")));
        Assert.False(string.IsNullOrWhiteSpace(Element(nuspec, "description")));
        Assert.StartsWith("https://github.com/", Element(nuspec, "projectUrl"));
        Assert.StartsWith("https://github.com/", Descendant(nuspec, "repository")?.Attribute("url")?.Value);
        Assert.Equal("README.md", Element(nuspec, "readme"));
        Assert.Contains("README.md", feed.Entries(id));
        Assert.True(File.Exists(feed.Package(id, "snupkg")), $"{id} has no symbol package");
    }

    [Theory]
    [InlineData("Chetah.Core")]
    [InlineData("Chetah.Postgres")]
    [InlineData("Chetah.Sqlite")]
    public void Libraries_ship_their_assembly_and_xml_docs(string id)
    {
        var entries = feed.Entries(id);

        Assert.Contains($"lib/net10.0/{id}.dll", entries);
        Assert.Contains($"lib/net10.0/{id}.xml", entries);
    }

    [Fact]
    public void Core_depends_on_no_other_Chetah_package()
    {
        Assert.DoesNotContain(Dependencies(feed.Nuspec("Chetah.Core")), dependency => dependency.Id.StartsWith("Chetah."));
    }

    /// <summary>Installing a provider is enough: NuGet brings in exactly the Core it was built with.</summary>
    [Theory]
    [InlineData("Chetah.Postgres", "Npgsql")]
    [InlineData("Chetah.Sqlite", "Microsoft.Data.Sqlite")]
    public void Providers_pin_the_matching_Core_and_bring_their_driver(string id, string driver)
    {
        var dependencies = Dependencies(feed.Nuspec(id));

        Assert.Contains(("Chetah.Core", $"[{feed.Version}]"), dependencies);
        Assert.Contains(dependencies, dependency => dependency.Id == driver);
        Assert.Equal(2, dependencies.Count);
    }

    /// <summary>The tool is self-contained in its package: both providers and their drivers travel
    /// with it, so it needs nothing from the repository or from the consumer project.</summary>
    [Fact]
    public void Cli_is_a_dotnet_tool_named_chetah_bundling_both_providers()
    {
        var nuspec = feed.Nuspec("Chetah.Cli");
        var entries = feed.Entries("Chetah.Cli");

        Assert.Equal("DotnetTool", Descendant(nuspec, "packageType")?.Attribute("name")?.Value);
        Assert.Empty(Dependencies(nuspec));

        var settings = XDocument.Parse(feed.ReadEntry("Chetah.Cli", "tools/net10.0/any/DotnetToolSettings.xml"));
        var command = settings.Descendants("Command").Single();
        Assert.Equal("chetah", command.Attribute("Name")?.Value);
        Assert.Equal("chetah.dll", command.Attribute("EntryPoint")?.Value);

        foreach (var assembly in new[]
                 {
                     "chetah.dll", "Chetah.Core.dll", "Chetah.Postgres.dll", "Chetah.Sqlite.dll",
                     "Npgsql.dll", "Microsoft.Data.Sqlite.dll", "SQLitePCLRaw.provider.e_sqlite3.dll",
                 })
            Assert.Contains($"tools/net10.0/any/{assembly}", entries);
    }

    private static string? Element(XElement nuspec, string name) => Descendant(nuspec, name)?.Value;

    private static XElement? Descendant(XElement nuspec, string name) =>
        nuspec.Descendants().FirstOrDefault(element => element.Name.LocalName == name);

    private static List<(string Id, string Version)> Dependencies(XElement nuspec) =>
        nuspec.Descendants()
            .Where(element => element.Name.LocalName == "dependency")
            .Select(element => (element.Attribute("id")!.Value, element.Attribute("version")!.Value))
            .ToList();
}

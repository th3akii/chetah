using Chetah.Cli.Services;
using Chetah.Cli.Tui;
using Spectre.Console.Testing;

namespace Chetah.Cli.Tests;

/// <summary>Tests that read <c>chetah.json</c> from the current directory change it, which is
/// process-wide, so they never run beside each other.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class CurrentDirectoryCollection
{
    public const string Name = "current directory";
}

/// <summary>Runs a test with the current directory set to a fresh temp folder.</summary>
internal sealed class TempCurrentDirectory : IDisposable
{
    private readonly string _previous = Environment.CurrentDirectory;

    public TempCurrentDirectory()
    {
        Path = Directory.CreateTempSubdirectory("chetah-cli-cwd-").FullName;
        Environment.CurrentDirectory = Path;
    }

    public string Path { get; }

    public void Dispose()
    {
        Environment.CurrentDirectory = _previous;
        Directory.Delete(Path, recursive: true);
    }
}

[Collection(CurrentDirectoryCollection.Name)]
public sealed class TuiAppTests
{
    [Fact]
    public async Task A_non_interactive_console_gets_a_pointer_to_the_cli_instead_of_a_menu()
    {
        var console = new TestConsole();

        var exit = await TuiApp.RunAsync(console, CancellationToken.None);

        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("chetah --help", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Initialize_with_the_suggested_defaults_creates_the_project_then_exit_returns_0()
    {
        using var directory = new TempCurrentDirectory();
        var console = new TestConsole().Interactive();

        // Menu without chetah.json: Preview, Apply, Repair, Generate, Initialize, Exit.
        Select(console, 4);
        foreach (var _ in ChetahProject.Keys)
            console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushKey(ConsoleKey.Enter); // past the package hint (no .csproj here)
        // Menu with chetah.json: ..., Configure, Exit.
        Select(console, 5);

        var exit = await TuiApp.RunAsync(console, CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, exit);
        var folder = System.IO.Path.Combine(directory.Path, ChetahProject.FolderName);
        var project = ChetahProject.Load(System.IO.Path.Combine(folder, ChetahProject.FileName));
        Assert.Equal("Chetah.Generated", project.Get("generate.namespace"));
        Assert.True(File.Exists(project.SchemaPath()));
        Assert.True(File.Exists(System.IO.Path.Combine(folder, ChetahProject.SchemaSchemaFileName)));
    }

    [Fact]
    public async Task Initialize_offers_the_provider_package_and_declining_leaves_the_project_file_alone()
    {
        using var directory = new TempCurrentDirectory();
        var csproj = System.IO.Path.Combine(directory.Path, "App.csproj");
        const string content = """<Project Sdk="Microsoft.NET.Sdk"></Project>""";
        File.WriteAllText(csproj, content);
        var console = new TestConsole().Interactive();

        Select(console, 4); // Initialize
        console.Input.PushTextWithEnter("sqlite"); // provider, the first key
        foreach (var _ in ChetahProject.Keys.Skip(1))
            console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushTextWithEnter("n"); // do not add the package
        console.Input.PushKey(ConsoleKey.Enter); // back to the menu
        Select(console, 5); // Exit

        var exit = await TuiApp.RunAsync(console, CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Equal(content, File.ReadAllText(csproj));
        Assert.Contains("Chetah.Sqlite", console.Output, StringComparison.Ordinal);
        Assert.Contains("dotnet add", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Editing_a_setting_rejects_an_invalid_value_and_saves_a_valid_one()
    {
        using var directory = new TempCurrentDirectory();
        ChetahProject.Init(directory.Path, new ChetahConfig(), force: false);
        var console = new TestConsole().Interactive();

        Select(console, 4); // Configure project
        Select(console, 5); // generate.namespace (provider, schema, migrations, connectionEnv, generate.out, …)
        console.Input.PushTextWithEnter("1bad");
        console.Input.PushTextWithEnter("My.Models");
        Select(console, 7); // Back
        Select(console, 5); // Exit

        var exit = await TuiApp.RunAsync(console, CancellationToken.None);

        Assert.Equal(ExitCodes.Ok, exit);
        Assert.Equal("My.Models", ChetahProject.Load(System.IO.Path.Combine(
            directory.Path, ChetahProject.FolderName, ChetahProject.FileName)).Get("generate.namespace"));
    }

    [Fact]
    public async Task Cancellation_ends_the_menu_with_130()
    {
        using var directory = new TempCurrentDirectory();
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        var exit = await TuiApp.RunAsync(new TestConsole().Interactive(), cancellation.Token);

        Assert.Equal(ExitCodes.Canceled, exit);
    }

    private static void Select(TestConsole console, int index)
    {
        for (var step = 0; step < index; step++)
            console.Input.PushKey(ConsoleKey.DownArrow);
        console.Input.PushKey(ConsoleKey.Enter);
    }
}

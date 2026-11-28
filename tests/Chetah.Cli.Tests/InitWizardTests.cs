using Chetah.Cli.Interactive;
using Chetah.Cli.Services;
using Spectre.Console.Testing;

namespace Chetah.Cli.Tests;

public sealed class InitWizardTests : IDisposable
{
    private const string Csproj = """<Project Sdk="Microsoft.NET.Sdk"></Project>""";

    // Loading a project applies its .env to the process: never touch the variable live tests read.
    private const string Env = "CHETAH_WIZARD_TEST_CONNECTION";

    private readonly string _root = Directory.CreateTempSubdirectory("chetah-cli-wizard-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string ConfigPath => Path.Combine(_root, ChetahProject.FolderName, ChetahProject.FileName);

    private Task<InitResult> RunAsync(TestConsole console, bool force = false) =>
        InitWizard.RunAsync(console, _root, new ChetahConfig { ConnectionEnv = Env }, force, CancellationToken.None);

    [Fact]
    public async Task Choosing_sqlite_writes_its_config_and_env_and_declining_the_package_leaves_the_project_untouched()
    {
        var csproj = Path.Combine(_root, "App.csproj");
        File.WriteAllText(csproj, Csproj);
        var console = new TestConsole().Interactive();
        console.Input.PushTextWithEnter("sqlite");
        console.Input.PushTextWithEnter("Data Source=app.db");
        console.Input.PushTextWithEnter("n");

        var result = await RunAsync(console);

        Assert.Contains(ConfigPath, result.Created);
        Assert.Equal(ChetahConfig.Sqlite, ChetahProject.Load(ConfigPath).Get("provider"));
        Assert.Contains($"{Env}=Data Source=app.db", File.ReadAllText(Path.Combine(_root, ".env")), StringComparison.Ordinal);
        Assert.Equal(Csproj, File.ReadAllText(csproj));
        Assert.Contains("Chetah.Sqlite", console.Output, StringComparison.Ordinal);
        Assert.Contains("dotnet add", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_a_project_postgres_is_explained_and_nothing_is_installed()
    {
        var console = new TestConsole().Interactive();
        console.Input.PushKey(ConsoleKey.Enter); // PostgreSQL
        console.Input.PushTextWithEnter(""); // skip .env

        await RunAsync(console);

        Assert.Equal(ChetahConfig.Postgres, ChetahProject.Load(ConfigPath).Get("provider"));
        Assert.False(File.Exists(Path.Combine(_root, ".env")));
        Assert.Contains("No .NET project found", console.Output, StringComparison.Ordinal);
        Assert.Contains("dotnet add package Chetah.Postgres", console.Output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Several_projects_are_never_installed_into()
    {
        File.WriteAllText(Path.Combine(_root, "A.csproj"), Csproj);
        File.WriteAllText(Path.Combine(_root, "B.csproj"), Csproj);
        var console = new TestConsole().Interactive();
        console.Input.PushKey(ConsoleKey.Enter);
        console.Input.PushTextWithEnter("");

        await RunAsync(console);

        Assert.Contains("Several .NET projects", console.Output, StringComparison.Ordinal);
        Assert.Equal(Csproj, File.ReadAllText(Path.Combine(_root, "A.csproj")));
    }

    [Fact]
    public async Task An_existing_config_is_kept_unless_overwriting_is_confirmed()
    {
        ChetahProject.Init(_root, new ChetahConfig { ConnectionEnv = Env }, force: false, ChetahConfig.Sqlite);
        var before = File.ReadAllText(ConfigPath);
        File.WriteAllText(Path.Combine(_root, ".env"), $"{Env}=Data Source=old.db");
        var console = new TestConsole().Interactive();
        console.Input.PushTextWithEnter("n"); // keep chetah.json; no provider question follows

        var result = await RunAsync(console);

        Assert.DoesNotContain(ConfigPath, result.Created);
        Assert.Equal(before, File.ReadAllText(ConfigPath));
        Assert.Equal($"{Env}=Data Source=old.db", File.ReadAllText(Path.Combine(_root, ".env")));
        Assert.Contains("Kept", console.Output, StringComparison.Ordinal);
    }
}

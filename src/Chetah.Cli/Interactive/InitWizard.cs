using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using Chetah.Cli.Services;
using Spectre.Console;

namespace Chetah.Cli.Interactive;

/// <summary><c>chetah init</c> at a terminal without <c>--provider</c>: asks for the provider, creates
/// the project like the scriptable command, optionally records the connection string in <c>.env</c>,
/// then offers to add the provider's NuGet package to the .NET project in the directory.</summary>
internal static class InitWizard
{
    /// <exception cref="ChetahException">Adding the package failed; the project files were created.</exception>
    public static async Task<InitResult> RunAsync(
        IAnsiConsole console, string directory, ChetahConfig config, bool force, CancellationToken cancellationToken)
    {
        var root = Path.GetFullPath(directory);
        var configPath = Path.Combine(root, ChetahProject.FolderName, ChetahProject.FileName);

        string? provider = null;
        if (File.Exists(configPath) && !force)
        {
            console.MarkupLineInterpolated($"[yellow]{configPath} already exists.[/]");
            force = await new ConfirmationPrompt("Overwrite it?") { DefaultValue = false }.ShowAsync(console, cancellationToken);
        }

        if (force || !File.Exists(configPath))
        {
            // A typed choice, not a menu: menus need ANSI, which a dumb terminal lacks.
            provider = await new TextPrompt<string>("Database provider, PostgreSQL or SQLite?")
                .AddChoices([ChetahConfig.Postgres, ChetahConfig.Sqlite])
                .DefaultValue(ChetahConfig.Postgres)
                .ShowAsync(console, cancellationToken);
        }

        var result = ChetahProject.Init(directory, config, force, provider);
        foreach (var path in result.Created)
            console.MarkupLineInterpolated($"Created {path}");
        if (!result.Created.Contains(configPath))
        {
            // The kept file decides the provider and the variable name, not this run's defaults.
            config = ChetahProject.Load(configPath).Config;
            console.MarkupLineInterpolated($"Kept {configPath} (provider {config.Provider}).");
        }

        await PromptConnectionAsync(console, root, config, cancellationToken);
        await OfferPackageAsync(console, root, config.Provider, cancellationToken);
        return result;
    }

    /// <summary>The package an application needs at runtime; the tool itself bundles both providers.</summary>
    private static string PackageId(string? provider) =>
        provider == ChetahConfig.Sqlite ? "Chetah.Sqlite" : "Chetah.Postgres";

    /// <summary>The tool's own version (without the source revision): every Chetah package ships with the same one.</summary>
    private static string PackageVersion =>
        typeof(InitWizard).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(InitWizard).Assembly.GetName().Version?.ToString(3)
        ?? "*";

    /// <summary>Adds the connection string to <c>.env</c> unless it already defines the variable;
    /// an empty answer skips it.</summary>
    private static async Task PromptConnectionAsync(IAnsiConsole console, string root, ChetahConfig config, CancellationToken cancellationToken)
    {
        var envPath = Path.Combine(root, DotEnv.FileName);
        var lines = File.Exists(envPath) ? File.ReadAllLines(envPath) : [];
        if (DotEnv.Parse(lines).Any(pair => pair.Key == config.ConnectionEnv))
        {
            console.MarkupLineInterpolated($"Kept {config.ConnectionEnv} in {envPath}.");
            return;
        }

        var sqlite = config.Provider == ChetahConfig.Sqlite;
        var example = sqlite ? "Data Source=app.db" : "Host=localhost;Database=app;Username=postgres;Password=...";
        var prompt = new TextPrompt<string>(
            $"Connection string for {config.ConnectionEnv} in .env [grey](e.g. {Markup.Escape(example)}; empty to skip)[/]:")
            .AllowEmpty();
        if (!sqlite)
            prompt.Secret();

        var connection = (await prompt.ShowAsync(console, cancellationToken)).Trim();
        if (connection.Length == 0)
        {
            console.MarkupLineInterpolated(
                $"Skipped .env: set {config.ConnectionEnv} in {envPath} or the environment before running migrations.");
            return;
        }

        var separator = lines.Length > 0 && !File.ReadAllText(envPath).EndsWith('\n') ? Environment.NewLine : "";
        File.AppendAllText(envPath, $"{separator}{config.ConnectionEnv}={connection}{Environment.NewLine}");
        console.MarkupLineInterpolated($"Wrote {config.ConnectionEnv} to {envPath}. Keep .env out of source control.");
    }

    /// <summary>Explains the provider's package and installs it only into the single project in
    /// <paramref name="root"/>: with none or several, choosing one is left to the user. Also used by the TUI.</summary>
    /// <exception cref="ChetahException"><c>dotnet add</c> failed.</exception>
    public static async Task OfferPackageAsync(IAnsiConsole console, string root, string? provider, CancellationToken cancellationToken)
    {
        var package = PackageId(provider);
        var version = PackageVersion;
        console.WriteLine();
        console.MarkupLineInterpolated(
            $"Your application needs the NuGet package [bold]{package}[/] (the chetah tool already bundles both providers).");

        var projects = Directory.GetFiles(root, "*.csproj");
        if (projects.Length != 1)
        {
            console.WriteLine(projects.Length == 0
                ? $"No .NET project found in {root}. From your project folder run:"
                : $"Several .NET projects found in {root}. Choose one and run:");
            console.WriteLine($"  dotnet add {(projects.Length == 0 ? "" : "<project> ")}package {package} --version {version}");
            return;
        }

        var project = projects[0];
        var name = Path.GetFileName(project);
        if (File.ReadAllText(project).Contains($"Include=\"{package}\"", StringComparison.OrdinalIgnoreCase))
        {
            console.MarkupLineInterpolated($"{name} already references {package}.");
            return;
        }

        var manual = $"dotnet add \"{project}\" package {package} --version {version}";
        if (!await new ConfirmationPrompt($"Add {Markup.Escape(package)} {Markup.Escape(version)} to {Markup.Escape(name)} now?").ShowAsync(console, cancellationToken))
        {
            console.MarkupLineInterpolated($"Not installed. Add it later with:{Environment.NewLine}  {manual}");
            return;
        }

        var (exitCode, output) = await DotnetAsync(["add", project, "package", package, "--version", version], cancellationToken);
        if (exitCode != 0)
        {
            console.WriteLine(output);
            throw new ChetahException(
                $"Could not add {package} to {name} (dotnet exited with {exitCode}). The project files were created; add the package with: {manual}",
                ExitCodes.Failed);
        }

        console.MarkupLineInterpolated($"[green]Added {package} {version} to {name}.[/]");
    }

    private static async Task<(int ExitCode, string Output)> DotnetAsync(string[] args, CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);

        Process process;
        try
        {
            process = Process.Start(info) ?? throw new Win32Exception("dotnet did not start.");
        }
        catch (Win32Exception exception)
        {
            return (-1, $"Could not run dotnet: {exception.Message}");
        }

        using (process)
        {
            var stdout = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw;
            }

            return (process.ExitCode, await stdout + await stderr);
        }
    }
}

using Chetah.Cli.Interactive;
using Chetah.Cli.Services;
using Chetah.CodeGen;
using Npgsql;
using Spectre.Console;

namespace Chetah.Cli.Tui;

/// <summary>The menu shown by <c>chetah</c> with no arguments. Plain prompts over the same services
/// as the CLI: every safety gate stays in the migration runner, and the TUI only chooses what to run
/// and how to show it.</summary>
internal static class TuiApp
{
    private const string Preview = "Preview migration";
    private const string Apply = "Apply migrations";
    private const string Repair = "Repair failed migration";
    private const string Generate = "Generate models";
    private const string Configure = "Configure project";
    private const string Initialize = "Initialize project";
    private const string Exit = "Exit";
    private const string Back = "Back";

    public static async Task<int> RunAsync(IAnsiConsole console, CancellationToken cancellationToken)
    {
        if (!console.Profile.Capabilities.Interactive)
        {
            console.WriteLine("The chetah TUI needs an interactive terminal. Run 'chetah --help' for the command-line interface.");
            return ExitCodes.Usage;
        }

        try
        {
            ChetahProject project;
            try
            {
                project = ChetahProject.Load();
            }
            catch (ChetahException exception)
            {
                // Nothing in the menu works without a readable config; 'chetah config' or an editor fixes it.
                console.MarkupLineInterpolated($"[red]{exception.Message}[/]");
                return exception.ExitCode;
            }

            WriteHeader(console, project);
            console.WriteLine();
            while (true)
            {
                var choice = await new SelectionPrompt<string>()
                    .Title("What would you like to do?")
                    .AddChoices(Preview, Apply, Repair, Generate, project.Exists ? Configure : Initialize, Exit)
                    .ShowAsync(console, cancellationToken);

                if (choice == Exit)
                    return ExitCodes.Ok;

                try
                {
                    switch (choice)
                    {
                        case Preview:
                            await PreviewAsync(console, project, cancellationToken);
                            break;
                        case Apply:
                            await ApplyAsync(console, project, cancellationToken);
                            break;
                        case Repair:
                            await RepairAsync(console, project, cancellationToken);
                            break;
                        case Generate:
                            await GenerateAsync(console, project, cancellationToken);
                            break;
                        default:
                            try
                            {
                                await ConfigureAsync(console, project, cancellationToken);
                            }
                            finally
                            {
                                // Init and Set change the in-memory config even when they fail; the
                                // file on disk is the truth.
                                project = ChetahProject.Load();
                            }
                            WriteHeader(console, project);
                            break;
                    }
                }
                catch (ChetahException exception)
                {
                    console.MarkupLineInterpolated($"[red]{exception.Message}[/]");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    console.MarkupLineInterpolated($"[red]I/O error: {exception.Message}[/]");
                }

                console.WriteLine();
            }
        }
        catch (OperationCanceledException)
        {
            console.WriteLine();
            console.MarkupLine("[yellow]Canceled.[/]");
            return ExitCodes.Canceled;
        }
    }

    private static void WriteHeader(IAnsiConsole console, ChetahProject project)
    {
        var schemaPath = project.SchemaPath();
        var env = project.Config.ConnectionEnv;
        var connection = Environment.GetEnvironmentVariable(env);

        var grid = new Grid().AddColumn().AddColumn();
        Row("Config", project.Exists ? project.ConfigPath : "no chetah.json — defaults");
        Row("Schema", schemaPath + (File.Exists(schemaPath) ? "" : " (missing)"));
        Row("Migrations", project.MigrationsDirectory(schemaPath));
        Row("Connection", env + (string.IsNullOrEmpty(connection) ? " (not set)" : " (set)"));
        if (!string.IsNullOrEmpty(connection))
            Row("Target", Target(connection));

        console.Write(new Rule("[bold]chetah[/]").LeftJustified());
        console.Write(grid);

        void Row(string name, string value) => grid.AddRow(new Text(name, new Style(Color.Grey)), new Text(value));
    }

    /// <summary>Host:Port/Database, never credentials.</summary>
    private static string Target(string connectionString)
    {
        try
        {
            var builder = new NpgsqlConnectionStringBuilder(connectionString);
            return $"{builder.Host}:{builder.Port}/{builder.Database ?? builder.Username}";
        }
        catch (ArgumentException)
        {
            return "invalid";
        }
    }

    private static MigrationRequest Request(ChetahProject project, MigrationCommand command, bool check = false)
    {
        var schemaPath = project.SchemaPath();
        return new MigrationRequest(command, schemaPath, project.MigrationsDirectory(schemaPath), project.ConnectionString(), check);
    }

    /// <summary>A read-only <c>diff --check</c>: the plan as a table, then whatever else the runner
    /// said. Returns false when the preview itself could not run.</summary>
    private static async Task<bool> PreviewAsync(IAnsiConsole console, ChetahProject project, CancellationToken cancellationToken)
    {
        var request = Request(project, MigrationCommand.Diff, check: true);
        console.MarkupLineInterpolated($"[grey]Comparing the schema with {Target(request.ConnectionString)}...[/]");
        var result = await MigrationService.RunAsync(
            request, MigrationPrompts.NonInteractive(false, false, false), null, cancellationToken);
        ThrowIfCanceled(result);

        var statements = result.Report.Statements;
        if (statements.Count > 0)
            console.Write(SpectrePrompts.StatementTable(statements, "Pending changes"));

        // The runner prints each statement as "-- note" lines, the SQL, then a blank line; the table
        // already shows those blocks.
        var inStatement = false;
        foreach (var line in result.Messages)
        {
            if (line.StartsWith("-- ", StringComparison.Ordinal))
                inStatement = true;
            else if (line.Length == 0)
                inStatement = false;
            else if (!inStatement)
                ConsoleLog.WriteLine(console, line);
        }

        if (result.Error is not null)
        {
            console.MarkupLineInterpolated($"[red]Preview failed (exit {result.ExitCode}): {result.Error}[/]");
            return false;
        }

        // Exit 3 is pending changes, the expected outcome of a preview with work to do.
        if (result.ExitCode is not (ExitCodes.Ok or ExitCodes.ChangesPending))
            console.MarkupLineInterpolated($"[red]Preview reported problems (exit {result.ExitCode}).[/]");
        return true;
    }

    private static async Task ApplyAsync(IAnsiConsole console, ChetahProject project, CancellationToken cancellationToken)
    {
        if (!await PreviewAsync(console, project, cancellationToken))
            return;

        var request = Request(project, MigrationCommand.Apply);
        var confirm = new ConfirmationPrompt($"Apply migrations to [bold]{Markup.Escape(Target(request.ConnectionString))}[/]?")
        {
            DefaultValue = false,
        };
        if (!await confirm.ShowAsync(console, cancellationToken))
        {
            console.MarkupLine("[grey]Nothing was applied.[/]");
            return;
        }

        await RunLiveAsync(console, request, "Apply", cancellationToken);
    }

    private static async Task RepairAsync(IAnsiConsole console, ChetahProject project, CancellationToken cancellationToken)
    {
        var request = Request(project, MigrationCommand.Repair);
        console.MarkupLine("Repair replaces a failed, rolled-back migration with one planned from the current schema, then applies it.");
        var confirm = new ConfirmationPrompt($"Repair on [bold]{Markup.Escape(Target(request.ConnectionString))}[/]?")
        {
            DefaultValue = false,
        };
        if (!await confirm.ShowAsync(console, cancellationToken))
            return;

        await RunLiveAsync(console, request, "Repair", cancellationToken);
    }

    private static async Task RunLiveAsync(IAnsiConsole console, MigrationRequest request, string action, CancellationToken cancellationToken)
    {
        MigrationResult result;
        using (var live = new ConsoleLog(console))
            result = await MigrationService.RunAsync(request, SpectrePrompts.Create(console, cancellationToken), live, cancellationToken);
        ThrowIfCanceled(result);

        if (result.ExitCode == ExitCodes.Ok)
            console.MarkupLineInterpolated($"[green]{action} succeeded.[/]");
        else
            console.MarkupLineInterpolated($"[red]{action} failed (exit {result.ExitCode}){(result.Error is null ? "." : ": " + result.Error)}[/]");
    }

    /// <summary>The service reports Ctrl+C as a result; the TUI treats it like a canceled prompt.</summary>
    private static void ThrowIfCanceled(MigrationResult result)
    {
        if (result.ExitCode == ExitCodes.Canceled)
            throw new OperationCanceledException();
    }

    private static async Task GenerateAsync(IAnsiConsole console, ChetahProject project, CancellationToken cancellationToken)
    {
        var schemaPath = project.SchemaPath();
        var outputDirectory = project.OutputDirectory();
        var @namespace = project.Namespace();
        var layout = project.Layout();

        var grid = new Grid().AddColumn().AddColumn();
        grid.AddRow(new Text("Schema", new Style(Color.Grey)), new Text(schemaPath));
        grid.AddRow(new Text("Output", new Style(Color.Grey)), new Text(outputDirectory));
        grid.AddRow(new Text("Namespace", new Style(Color.Grey)), new Text(@namespace));
        grid.AddRow(new Text("Layout", new Style(Color.Grey)), new Text(GeneratedOutput.LayoutName(layout)));
        console.Write(grid);

        if (!await new ConfirmationPrompt("Generate models?").ShowAsync(console, cancellationToken))
            return;

        var outcome = await CodeGenCli.GenerateAsync(schemaPath, outputDirectory, @namespace, layout, cancellationToken);
        if (outcome.Result is not { } result)
        {
            console.MarkupLineInterpolated($"[red]Generate failed (exit {outcome.ExitCode}): {outcome.Error}[/]");
            return;
        }

        console.MarkupLineInterpolated(
            $"[green]Wrote {result.Written.Count} file(s), removed {result.Deleted.Count} obsolete file(s) in {outputDirectory}.[/]");
        foreach (var path in result.Preserved)
            console.MarkupLineInterpolated($"[yellow]Preserved '{path}': it is no longer generated but is not marked as generated.[/]");
    }

    private static async Task ConfigureAsync(IAnsiConsole console, ChetahProject project, CancellationToken cancellationToken)
    {
        if (!project.Exists)
        {
            // A project without chetah.json carries the defaults, so they are the suggested values.
            foreach (var key in ChetahProject.Keys)
                project.Set(key, await AskAsync(console, key, project.Get(key), cancellationToken));

            foreach (var path in ChetahProject.Init(Environment.CurrentDirectory, project.Config, force: false))
                console.MarkupLineInterpolated($"[green]Created {path}[/]");
            return;
        }

        while (true)
        {
            var table = new Table().Border(TableBorder.Rounded).AddColumn("Key").AddColumn("Value");
            foreach (var key in ChetahProject.Keys)
                table.AddRow(new Text(key), new Text(project.Get(key)));
            console.Write(table);

            var choice = await new SelectionPrompt<string>()
                .Title("Edit which setting?")
                .AddChoices(ChetahProject.Keys)
                .AddChoices(Back)
                .ShowAsync(console, cancellationToken);
            if (choice == Back)
                return;

            var value = await AskAsync(console, choice, project.Get(choice), cancellationToken);
            project.Set(choice, value);
            project.Save();
            console.MarkupLineInterpolated($"[green]Saved {choice} = {value}[/]");
        }
    }

    private static Task<string> AskAsync(IAnsiConsole console, string key, string current, CancellationToken cancellationToken)
    {
        if (key == "generate.layout")
        {
            return new SelectionPrompt<string>()
                .Title(key)
                .AddChoices("split", "single")
                .DefaultValue(current.ToLowerInvariant())
                .ShowAsync(console, cancellationToken);
        }

        return new TextPrompt<string>(key)
            .DefaultValue(current)
            .Validate(value => ChetahProject.Validate(key, value) is { } error
                ? ValidationResult.Error($"[red]{Markup.Escape(error)}[/]")
                : ValidationResult.Success())
            .ShowAsync(console, cancellationToken);
    }
}

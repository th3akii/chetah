using System.Data.Common;
using Chetah.Cli.Interactive;
using Chetah.Cli.Services;
using Chetah.Cli.Generation;
using Chetah.Db;
using Spectre.Console;

namespace Chetah.Cli.Tui;

/// <summary>The menu shown by <c>chetah</c> with no arguments. Prompts over the same services as the
/// CLI: every safety gate stays in the migration runner, and the TUI only chooses what to run and how
/// to show it. Each action gets a fresh screen under the project header and ends with a pause, so
/// its result is read before the menu replaces it.</summary>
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

    private static readonly Style Accent = new(Color.Aqua);

    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.Ordinal)
    {
        [Preview] = "read-only diff of the schema against the database",
        [Apply] = "preview, confirm, then apply in one transaction",
        [Repair] = "replace a rolled-back migration with a fresh plan",
        [Generate] = "write the typed C# models",
        [Configure] = "edit chetah/chetah.json",
        [Initialize] = "create the chetah project folder",
        [Exit] = "",
    };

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

            while (true)
            {
                Screen(console, project);
                var choice = await new SelectionPrompt<string>()
                    .Title("[bold]What would you like to do?[/]")
                    .HighlightStyle(Accent)
                    .UseConverter(name => Descriptions[name].Length == 0
                        ? name
                        : $"{name,-24}[grey]{Descriptions[name]}[/]")
                    .AddChoices(Preview, Apply, Repair, Generate, project.Exists ? Configure : Initialize, Exit)
                    .ShowAsync(console, cancellationToken);

                if (choice == Exit)
                    return ExitCodes.Ok;

                console.Write(new Rule($"[bold]{choice}[/]").LeftJustified().RuleStyle(Accent));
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
                            if (choice == Configure)
                                continue;
                            break;
                    }
                }
                catch (ChetahException exception)
                {
                    Outcome(console, false, exception.Message);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Outcome(console, false, $"I/O error: {exception.Message}");
                }

                console.WriteLine();
                await new TextPrompt<string>("[grey]Press Enter to return to the menu[/]")
                    .AllowEmpty()
                    .ShowAsync(console, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            console.WriteLine();
            console.MarkupLine("[yellow]Canceled.[/]");
            return ExitCodes.Canceled;
        }
    }

    /// <summary>A fresh screen: the project header, then whatever the action prints.</summary>
    private static void Screen(IAnsiConsole console, ChetahProject project)
    {
        console.Clear(home: true);

        var schemaPath = project.SchemaPath();
        var migrations = project.MigrationsDirectory(schemaPath);
        var env = project.Config.ConnectionEnv;
        var connection = Environment.GetEnvironmentVariable(env);

        var grid = new Grid().AddColumn(new GridColumn().PadRight(2)).AddColumn();
        Row("Project", project.Exists
            ? Markup.Escape(Relative(project.ConfigPath))
            : "[yellow]no chetah.json[/] [grey]— defaults apply[/]");
        Row("Provider", string.IsNullOrEmpty(connection) ? "[grey]—[/]" : ProviderLabel(project, connection));
        Row("Schema", Markup.Escape(Relative(schemaPath))
            + (File.Exists(schemaPath) ? "" : " [red]missing[/]"));
        Row("Migrations", Markup.Escape(Relative(migrations)) + " [grey]·[/] " + MigrationSummary(migrations));
        Row("Database", string.IsNullOrEmpty(connection)
            ? $"[red]{Markup.Escape(env)} is not set[/]"
            : $"{Markup.Escape(Target(connection))} [grey]via {Markup.Escape(env)}[/]");

        console.Write(new Panel(grid)
            .Header($" [bold]chetah[/] [grey]{Version}[/] ")
            .BorderStyle(Accent)
            .RoundedBorder()
            .Expand());
        console.WriteLine();

        void Row(string name, string markup) => grid.AddRow(new Text(name, new Style(Color.Grey)), new Markup(markup));
    }

    /// <summary>The configured provider, or the one the connection string names. A string that names
    /// neither is shown as unknown rather than failing the menu.</summary>
    private static string ProviderLabel(ChetahProject project, string connectionString)
    {
        try
        {
            return Markup.Escape(project.Provider(connectionString: connectionString));
        }
        catch (ChetahException)
        {
            return "[red]unknown[/]";
        }
    }

    /// <summary>What the journal records, read from disk only: whether each migration ran is the
    /// database's to say, and opening the menu must not need a connection.</summary>
    private static string MigrationSummary(string directory)
    {
        try
        {
            var store = new MigrationStore(directory);
            var entries = store.ReadJournal().Entries;
            if (entries.Count == 0)
                return "[grey]none recorded[/]";

            var failed = entries.Count(entry => store.ReadFailure(entry.Id) is not null);
            return $"[grey]{entries.Count} recorded[/]"
                + (failed == 0 ? "" : $" [red]· {failed} failed: choose {Apply} or {Repair}[/]");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return "[red]journal unreadable[/]";
        }
    }

    private static readonly string Version =
        typeof(TuiApp).Assembly.GetName().Version is { } version ? $"{version.Major}.{version.Minor}.{version.Build}" : "";

    private static string Relative(string path) => Path.GetRelativePath(Environment.CurrentDirectory, path);

    /// <summary>The closing line of an action: one colored verdict instead of another log line.</summary>
    private static void Outcome(IAnsiConsole console, bool ok, string message)
    {
        console.WriteLine();
        console.Write(new Rule(ok ? $"[green]{Markup.Escape(message)}[/]" : $"[red]{Markup.Escape(message)}[/]")
            .LeftJustified()
            .RuleStyle(new Style(ok ? Color.Green : Color.Red)));
    }

    /// <summary>Host:Port/Database, never credentials.</summary>
    private static string Target(string connectionString)
    {
        try
        {
            var builder = new DbConnectionStringBuilder { ConnectionString = connectionString };
            var host = Value(builder, "Host") ?? Value(builder, "Server") ?? Value(builder, "Data Source");
            if (host is null)
                return "invalid";

            return $"{host}:{Value(builder, "Port") ?? "5432"}/"
                + (Value(builder, "Database") ?? Value(builder, "Initial Catalog") ?? Value(builder, "Username") ?? Value(builder, "User ID"));
        }
        catch (ArgumentException)
        {
            return "invalid";
        }

        static string? Value(DbConnectionStringBuilder builder, string key) =>
            builder.TryGetValue(key, out var value) ? value?.ToString() : null;
    }

    private static MigrationRequest Request(ChetahProject project, MigrationCommand command, bool check = false)
    {
        var schemaPath = project.SchemaPath();
        var connectionString = project.ConnectionString();
        return new MigrationRequest(
            command,
            schemaPath,
            project.MigrationsDirectory(schemaPath),
            connectionString,
            check,
            Provider: project.Provider(connectionString: connectionString));
    }

    /// <summary>A read-only <c>migrate diff --check</c>: the plan as colored statement blocks, then whatever
    /// else the runner said. Returns false when the preview itself could not run.</summary>
    private static async Task<bool> PreviewAsync(IAnsiConsole console, ChetahProject project, CancellationToken cancellationToken)
    {
        var request = Request(project, MigrationCommand.Diff, check: true);
        var result = await console.Status()
            .Spinner(Spinner.Known.Dots)
            .SpinnerStyle(Accent)
            .StartAsync(
                $"Comparing the schema with {Markup.Escape(Target(request.ConnectionString))}…",
                _ => MigrationService.RunAsync(
                    request, MigrationPrompts.NonInteractive(false, false, false), null, cancellationToken));
        ThrowIfCanceled(result);

        var statements = result.Report.Statements;
        if (statements.Count > 0)
            console.Write(SpectrePrompts.Plan(statements, "Pending changes"));

        // The runner prints each statement as "-- note" lines, the SQL, then a blank line; the plan
        // above already shows those blocks. The summary line is the plan's header too.
        var inStatement = false;
        foreach (var line in result.Messages)
        {
            if (line.StartsWith("-- ", StringComparison.Ordinal))
                inStatement = true;
            else if (line.Length == 0)
                inStatement = false;
            else if (!inStatement && !line.Contains("statement(s);", StringComparison.Ordinal))
                ConsoleLog.WriteLine(console, line);
        }

        if (result.Error is not null)
        {
            Outcome(console, false, $"Preview failed (exit {result.ExitCode}): {result.Error}");
            return false;
        }

        // Exit 3 is pending changes, the expected outcome of a preview with work to do.
        if (result.ExitCode is not (ExitCodes.Ok or ExitCodes.ChangesPending))
            Outcome(console, false, $"Preview reported problems (exit {result.ExitCode}).");
        else if (statements.Any(statement => statement.Refusal is not null))
            Outcome(console, false, "Refused statements block this plan: apply would write nothing.");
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
            console.MarkupLine("[grey]Canceled: nothing was applied.[/]");
            return;
        }

        await RunLiveAsync(console, request, "Apply", cancellationToken);
    }

    private static async Task RepairAsync(IAnsiConsole console, ChetahProject project, CancellationToken cancellationToken)
    {
        var request = Request(project, MigrationCommand.Repair);
        console.MarkupLine("[grey]Repair replaces a failed, rolled-back migration with one planned from the current schema, then applies it. The previous attempt is archived.[/]");
        var confirm = new ConfirmationPrompt($"Repair on [bold]{Markup.Escape(Target(request.ConnectionString))}[/]?")
        {
            DefaultValue = false,
        };
        if (!await confirm.ShowAsync(console, cancellationToken))
        {
            console.MarkupLine("[grey]Canceled: nothing was repaired.[/]");
            return;
        }

        await RunLiveAsync(console, request, "Repair", cancellationToken);
    }

    private static async Task RunLiveAsync(IAnsiConsole console, MigrationRequest request, string action, CancellationToken cancellationToken)
    {
        console.WriteLine();
        console.Write(new Rule($"[grey]{action} log[/]").LeftJustified().RuleStyle(new Style(Color.Grey)));
        MigrationResult result;
        using (var live = new ConsoleLog(console))
            result = await MigrationService.RunAsync(request, SpectrePrompts.Create(console, cancellationToken), live, cancellationToken);
        ThrowIfCanceled(result);

        var applied = result.Report.Applied;
        if (result.ExitCode == ExitCodes.Ok)
            Outcome(console, true, applied.Count == 0
                ? $"{action} succeeded: nothing to apply"
                : $"{action} succeeded: {string.Join(", ", applied)}");
        else
            Outcome(console, false, $"{action} failed (exit {result.ExitCode}){(result.Error is null ? "" : ": " + result.Error)}");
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

        var grid = new Grid().AddColumn(new GridColumn().PadRight(2)).AddColumn();
        grid.AddRow(new Text("Schema", new Style(Color.Grey)), new Text(Relative(schemaPath)));
        grid.AddRow(new Text("Output", new Style(Color.Grey)), new Text(Relative(outputDirectory)));
        grid.AddRow(new Text("Namespace", new Style(Color.Grey)), new Text(@namespace));
        grid.AddRow(new Text("Layout", new Style(Color.Grey)), new Text(GeneratedOutput.LayoutName(layout)));
        console.Write(grid);
        console.WriteLine();

        if (!await new ConfirmationPrompt("Generate models?").ShowAsync(console, cancellationToken))
        {
            console.MarkupLine("[grey]Canceled: nothing was written.[/]");
            return;
        }

        var outcome = await CodeGenCli.GenerateAsync(schemaPath, outputDirectory, @namespace, layout, cancellationToken);
        if (outcome.Result is not { } result)
        {
            Outcome(console, false, $"Generate failed (exit {outcome.ExitCode}): {outcome.Error}");
            return;
        }

        foreach (var path in result.Written)
            console.MarkupLineInterpolated($"  [green]wrote[/]    {path}");
        foreach (var path in result.Deleted)
            console.MarkupLineInterpolated($"  [grey]removed[/]  {path}");
        foreach (var path in result.Preserved)
            console.MarkupLineInterpolated($"  [yellow]kept[/]     {path} [grey](no longer generated, but not marked as generated)[/]");
        Outcome(console, true, $"Wrote {result.Written.Count} file(s), removed {result.Deleted.Count}");
    }

    private static async Task ConfigureAsync(IAnsiConsole console, ChetahProject project, CancellationToken cancellationToken)
    {
        if (!project.Exists)
        {
            // A project without chetah.json carries the defaults, so they are the suggested values.
            foreach (var key in ChetahProject.Keys)
                project.Set(key, await AskAsync(console, key, project.Get(key), cancellationToken));

            foreach (var path in ChetahProject.Init(Environment.CurrentDirectory, project.Config, force: false).Created)
                console.MarkupLineInterpolated($"[green]Created {path}[/]");
            await InitWizard.OfferPackageAsync(console, Environment.CurrentDirectory, project.Config.Provider, cancellationToken);
            return;
        }

        while (true)
        {
            var table = new Spectre.Console.Table().Border(TableBorder.Rounded).AddColumn("Key").AddColumn("Value");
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

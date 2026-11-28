using System.CommandLine;
using System.CommandLine.Help;
using System.CommandLine.Parsing;
using System.Text.Encodings.Web;
using System.Text.Json;
using Chetah.Cli.Interactive;
using Chetah.Cli.Services;
using Chetah.Cli.Generation;
using Spectre.Console;

namespace Chetah.Cli.Commands;

/// <summary>The scriptable <c>chetah</c> command line. Parsing and help come from System.CommandLine;
/// every operation runs through the shared services, so the CLI and the TUI behave identically.
/// Writes only to the given writers, never to <see cref="Console"/>, so tests can capture it.</summary>
internal static class CliApp
{
    public static Task<int> RunAsync(string[] args, TextWriter output, TextWriter error, bool interactive, CancellationToken cancellationToken) =>
        new Cli(output, error, interactive).RunAsync(args, cancellationToken);

    /// <summary>What a command produced. Human output is written while it runs; this is what remains
    /// to report: the exit code, the error line and, for <c>--json</c>, the envelope contents.</summary>
    private sealed record Outcome(int ExitCode, string? Error, IReadOnlyList<string> Messages, object? Data)
    {
        public static Outcome Ok(object data) => new(ExitCodes.Ok, null, [], data);

        public static Outcome Failed(int exitCode, string error) => new(exitCode, error, [], null);
    }

    /// <summary>The single object <c>--json</c> writes. Property order is part of the contract.</summary>
    private sealed record Envelope(string? Command, bool Ok, int ExitCode, string? Error, IReadOnlyList<string> Messages, object? Data);

    /// <param name="console">Human output over the output writer; null in <c>--json</c> mode, where
    /// nothing but the envelope may be written.</param>
    private delegate Task<Outcome> Handler(ParseResult parse, IAnsiConsole? console, CancellationToken cancellationToken);

    /// <summary>One invocation: the writers, plus the symbols built for it. Symbols are created per
    /// run because System.CommandLine records every parent a symbol is added to.</summary>
    private sealed class Cli(TextWriter output, TextWriter error, bool interactive)
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            WriteIndented = true,
            // Output goes to terminals and scripts, never into HTML: keep quotes in SQL readable.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        private readonly Option<bool> _json = new("--json")
        {
            Description = "Write exactly one JSON object to stdout: {command, ok, exitCode, error, messages, data}. "
                + "Never prompts; decisions come from flags only.",
            Recursive = true,
        };

        private readonly Option<string> _config = new("--config")
        {
            Description = "Path to chetah.json (or its directory). Default: chetah/chetah.json in the current "
                + "directory or a parent, else ./chetah.json. Paths inside it are relative to the file.",
            HelpName = "path",
            Recursive = true,
        };

        private readonly Option<bool> _noInput = new("--no-input")
        {
            Description = "Never prompt, even in a terminal: answer every confirmation from flags (refuse by default).",
            Recursive = true,
        };

        private RootCommand _root = null!;

        public async Task<int> RunAsync(string[] args, CancellationToken cancellationToken)
        {
            _root = BuildRoot();
            var parse = _root.Parse(args);

            // Help clears parse errors when invoked; anything else with errors is a usage problem and
            // must exit 2 (System.CommandLine would exit 1) and honor --json.
            if (parse.Errors.Count > 0 && parse.Action is not HelpAction)
                return ParseFailed(parse);

            return await InvokeAsync(parse, output, cancellationToken);
        }

        private Task<int> InvokeAsync(ParseResult parse, TextWriter helpOutput, CancellationToken cancellationToken) =>
            parse.InvokeAsync(
                new InvocationConfiguration
                {
                    Output = helpOutput,
                    Error = error,
                    // Program owns Ctrl+C: the first press cancels our token, the second kills.
                    ProcessTerminationTimeout = null,
                    EnableDefaultExceptionHandler = false,
                },
                cancellationToken);

        private int ParseFailed(ParseResult parse)
        {
            var messages = parse.Errors.Select(parseError => parseError.Message).ToArray();
            if (IsJson(parse))
                return Report(CommandName(parse.CommandResult), new Outcome(ExitCodes.Usage, string.Join(" ", messages), [], null), json: true);

            foreach (var message in messages)
                error.WriteLine($"error: {message}");
            error.WriteLine($"Run '{string.Join(" ", ["chetah", .. CommandPath(parse.CommandResult), "--help"])}' for usage.");
            return ExitCodes.Usage;
        }

        /// <summary>A parse error can sit on any token, so read <c>--json</c> leniently: an
        /// unparseable value counts as absent rather than hiding the real error.</summary>
        private bool IsJson(ParseResult parse)
        {
            try
            {
                return parse.GetValue(_json);
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        private RootCommand BuildRoot()
        {
            var root = new RootCommand(
                """
                Chetah: PostgreSQL and SQLite schema migrations and typed model generation, configured by
                chetah/chetah.json. Run 'chetah' without arguments in a terminal to open the interactive interface.

                Project: 'chetah init' creates chetah/ with chetah.json, a starter schema.json and the bundled
                JSON Schema for the chosen provider (chetah.schema.json) plus the configuration schema, so an
                editor validates schema.json while you type. chetah/chetah.json is found in the current
                directory or a parent; a chetah.json in the current directory still works. Paths inside it are
                relative to its directory.

                Connection: the connection string is never stored. It comes from --connection, else from the
                environment variable named by connectionEnv (default CHETAH_CONNECTION_STRING), after loading a
                .env file at the project root (real environment variables win). The provider comes from
                "provider" in the configuration or --provider, and is otherwise inferred from the connection
                string.

                Safety: runs without a terminal (redirected, CI, --json, --no-input) never prompt and refuse by
                default. --allow-destructive accepts destructive statements, 'migrate repair' needs --yes, and a
                migration that previously failed is replayed only with 'migrate apply --retry-failed'. In a
                terminal you are asked instead; a flag that is set answers its question without asking.

                Exit codes: 0 success, 1 failed or refused, 2 usage or configuration error,
                3 'migrate diff --check' found pending changes, 130 canceled.
                """)
            {
                _json,
                _config,
                _noInput,
                InitCommand(),
                ConfigCommand(),
                MigrateCommand(),
                GenerateCommand(),
            };
            SetGroupAction(root);
            return root;
        }

        private Command InitCommand()
        {
            var defaults = new ChetahConfig();
            var dir = new Option<string>("--dir")
            {
                Description = "Directory to create the chetah folder in. Default: the current directory.",
                HelpName = "path",
                DefaultValueFactory = _ => ".",
            };
            var schema = new Option<string>("--schema")
            {
                Description = $"Schema file, relative to chetah.json. Created with a starter table when missing. Default: {defaults.Schema}.",
                HelpName = "path",
            };
            var migrations = new Option<string>("--migrations")
            {
                Description = $"Migrations directory, relative to chetah.json. Default: {defaults.Migrations}.",
                HelpName = "path",
            };
            var connectionEnv = new Option<string>("--connection-env")
            {
                Description = $"Name of the environment variable holding the connection string. Default: {ChetahConfig.DefaultConnectionEnv}.",
                HelpName = "name",
            };
            var outDir = new Option<string>("--out")
            {
                Description = $"Directory for generated models, relative to chetah.json. Default: {defaults.Generate.Out}.",
                HelpName = "dir",
            };
            var @namespace = new Option<string>("--namespace")
            {
                Description = $"Namespace of generated models. Default: {defaults.Generate.Namespace}.",
                HelpName = "ns",
            };
            var layout = LayoutOption($"File layout of generated models. Default: {defaults.Generate.Layout}.");
            var provider = new Option<string>("--provider")
            {
                Description = "Database provider the starter schema targets: 'postgres' or 'sqlite'. "
                    + "Default: keep an existing project's provider, else postgres. Without it, in a terminal, "
                    + "init asks for the provider, the connection string and whether to add the provider's NuGet package.",
                HelpName = "postgres|sqlite",
            };
            var force = new Option<bool>("--force") { Description = "Overwrite an existing chetah.json." };

            var command = new Command(
                "init",
                "Create chetah/chetah.json and a starter schema when missing, and write (or refresh) the bundled "
                + "JSON Schema for the provider plus the configuration schema. Existing chetah.json and schema file "
                + "are kept, unless --force overwrites chetah.json.")
            {
                dir, schema, migrations, connectionEnv, outDir, @namespace, layout, provider, force,
            };

            SetAction(command, async (parse, console, cancellationToken) =>
            {
                var config = new ChetahConfig();
                config.Schema = parse.GetValue(schema) ?? config.Schema;
                config.Migrations = parse.GetValue(migrations) ?? config.Migrations;
                config.ConnectionEnv = parse.GetValue(connectionEnv) ?? config.ConnectionEnv;
                config.Generate.Out = parse.GetValue(outDir) ?? config.Generate.Out;
                config.Generate.Namespace = parse.GetValue(@namespace) ?? config.Generate.Namespace;
                config.Generate.Layout = parse.GetValue(layout) ?? config.Generate.Layout;

                // An explicit provider, --json, --no-input or no terminal means a script: never prompt.
                if (console is not null && parse.GetValue(provider) is null && CanPrompt(parse))
                {
                    var asked = await InitWizard.RunAsync(console, parse.GetValue(dir)!, config, parse.GetValue(force), cancellationToken);
                    return Outcome.Ok(new { configPath = asked.ConfigPath, created = asked.Created });
                }

                var result = ChetahProject.Init(parse.GetValue(dir)!, config, parse.GetValue(force), parse.GetValue(provider));
                if (console is not null)
                {
                    foreach (var path in result.Created)
                        output.WriteLine($"Created {path}");
                }

                return Outcome.Ok(new { configPath = result.ConfigPath, created = result.Created });
            });
            return command;
        }

        private Command ConfigCommand()
        {
            var keys = $"Keys: {string.Join(", ", ChetahProject.Keys)}.";

            var list = new Command("list", "Show every setting, with defaults filled in when chetah.json does not exist.");
            SetAction(list, (parse, console, _) =>
            {
                var project = ChetahProject.Load(parse.GetValue(_config));
                var values = ChetahProject.Keys.ToDictionary(key => key, project.Get);
                if (console is not null)
                {
                    foreach (var (key, value) in values)
                        output.WriteLine($"{key} = {(value.Length == 0 ? "(inferred)" : value)}");
                    if (!project.Exists)
                        output.WriteLine($"({project.ConfigPath} does not exist: these are the defaults.)");
                }

                return Task.FromResult(Outcome.Ok(new { configPath = project.ConfigPath, exists = project.Exists, values }));
            });

            var getKey = new Argument<string>("key") { Description = keys };
            var get = new Command("get", "Print one setting's value.") { getKey };
            SetAction(get, (parse, console, _) =>
            {
                var key = parse.GetValue(getKey)!;
                var value = ChetahProject.Load(parse.GetValue(_config)).Get(key);
                if (console is not null)
                    output.WriteLine(value);
                return Task.FromResult(Outcome.Ok(new { key, value }));
            });

            var setKey = new Argument<string>("key") { Description = keys };
            var setValue = new Argument<string>("value")
            {
                Description = "The new value. Paths are relative to chetah.json; generate.layout is split or single.",
            };
            var set = new Command("set", "Validate and save one setting. Creates chetah.json when it does not exist.") { setKey, setValue };
            SetAction(set, (parse, console, _) =>
            {
                var key = parse.GetValue(setKey)!;
                var project = ChetahProject.Load(parse.GetValue(_config));
                project.Set(key, parse.GetValue(setValue)!);
                project.Save();
                var value = project.Get(key);
                if (console is not null)
                    output.WriteLine($"{key} = {value}  ({project.ConfigPath})");
                return Task.FromResult(Outcome.Ok(new { configPath = project.ConfigPath, key, value }));
            });

            var config = new Command("config", $"Show or change chetah.json settings. {keys}") { list, get, set };
            SetGroupAction(config);
            return config;
        }

        private Command MigrateCommand()
        {
            var migrate = new Command(
                "migrate",
                "Diff, apply or repair migrations. Running 'chetah migrate' alone does what 'migrate diff' does, "
                + "then shows the subcommands.")
            {
                MigrationSubcommand(MigrationCommand.Diff),
                MigrationSubcommand(MigrationCommand.Apply),
                MigrationSubcommand(MigrationCommand.Repair),
            };

            // Bare `migrate` = `migrate diff` plus this help. --json gets only the diff envelope, so
            // stdout stays one JSON object.
            migrate.SetAction(async (parse, cancellationToken) =>
            {
                var exit = await InvokeAsync(WithGlobals(parse, "migrate", "diff"), output, cancellationToken);
                if (!IsJson(parse))
                    await InvokeAsync(_root.Parse(["migrate", "--help"]), error, cancellationToken);
                return exit;
            });
            return migrate;
        }

        private Command MigrationSubcommand(MigrationCommand kind)
        {
            var schema = new Option<string>("--schema")
            {
                Description = "Schema file. Default: 'schema' from chetah.json. Relative to the current directory.",
                HelpName = "path",
            };
            var migrations = new Option<string>("--migrations")
            {
                Description = "Migrations directory. Default: 'migrations' from chetah.json, or 'migrations' beside "
                    + "the schema file without chetah.json.",
                HelpName = "dir",
            };
            var connection = new Option<string>("--connection")
            {
                Description = "Connection string. Default: the environment variable named by connectionEnv "
                    + $"(default {ChetahConfig.DefaultConnectionEnv}). Prefer the variable: arguments are visible to other processes.",
                HelpName = "string",
            };
            var providerOption = new Option<string>("--provider")
            {
                Description = "Database provider, 'postgres' or 'sqlite'. Default: 'provider' from chetah.json, "
                    + "else inferred from the connection string.",
                HelpName = "postgres|sqlite",
            };
            var dropAdd = new Option<string[]>("--drop-add")
            {
                Description = "Declare <table> or <table.column> as new, so a vanished object plus a new one plan as "
                    + "drop + add instead of a rename. Repeatable.",
                HelpName = "object",
            };
            var check = new Option<bool>("--check")
            {
                Description = "Read-only: write nothing, take no lock, exit 3 when a migration would be generated. For CI.",
            };
            var allowDestructive = new Option<bool>("--allow-destructive")
            {
                Description = "Accept destructive statements (drops, narrowing changes) without asking.",
            };
            var retryFailed = new Option<bool>("--retry-failed")
            {
                Description = "Replay a migration that previously failed and was rolled back, unchanged.",
            };
            var yes = new Option<bool>("--yes")
            {
                Description = "Confirm replacing the failed migration without asking.",
            };

            var command = kind switch
            {
                MigrationCommand.Diff => new Command(
                    "diff",
                    "Compare the schema file with the database and print the SQL a migration would run. Executes no DDL "
                    + "(missing \"$id\" members are still written to the schema file). "
                    + "Exit codes: 0 done, 1 failed, 2 usage, 3 with --check when changes are pending.")
                {
                    check,
                },
                MigrationCommand.Apply => new Command(
                    "apply",
                    "Record pending schema changes as a new migration, then run every unapplied migration, each in one "
                    + "transaction. Destructive statements need confirmation (typed 'yes', or --allow-destructive). "
                    + "A migration that previously failed is replayed only after you choose to, or with --retry-failed. "
                    + "Exit codes: 0 applied or nothing to do, 1 failed or refused, 2 usage.")
                {
                    allowDestructive, retryFailed,
                },
                _ => new Command(
                    "repair",
                    "Replace the single migration that failed and was rolled back with a fresh plan from the current "
                    + "schema, then run it. Needs confirmation (typed 'yes', or --yes); destructive statements also need "
                    + "--allow-destructive. Exit codes: 0 repaired, 1 failed or refused, 2 usage.")
                {
                    allowDestructive, yes,
                },
            };
            command.Add(schema);
            command.Add(migrations);
            command.Add(connection);
            command.Add(providerOption);
            command.Add(dropAdd);

            SetAction(command, async (parse, console, cancellationToken) =>
            {
                var project = ChetahProject.Load(parse.GetValue(_config));
                var schemaPath = project.SchemaPath(parse.GetValue(schema));
                var connectionOverride = parse.GetValue(connection);
                // The provider is validated before the connection is resolved, so a bad --provider
                // reports itself even when the environment variable is unset.
                var provider = project.Provider(parse.GetValue(providerOption), connectionOverride);
                var connectionString = project.ConnectionString(connectionOverride);
                var request = new MigrationRequest(
                    kind,
                    schemaPath,
                    project.MigrationsDirectory(schemaPath, parse.GetValue(migrations)),
                    connectionString,
                    Check: parse.GetValue(check),
                    DropAdd: parse.GetValue(dropAdd) ?? [],
                    Provider: provider);

                var prompts = Prompts(
                    parse,
                    console,
                    parse.GetValue(allowDestructive),
                    parse.GetValue(retryFailed),
                    parse.GetValue(yes),
                    cancellationToken);

                MigrationResult result;
                using (var live = console is null ? null : new ConsoleLog(console))
                    result = await MigrationService.RunAsync(request, prompts, live, cancellationToken);

                var report = result.Report;
                return new Outcome(result.ExitCode, result.Error, result.Messages, new
                {
                    provider,
                    schema = request.SchemaPath,
                    migrations = request.MigrationsDirectory,
                    changesPending = report.ChangesPending,
                    statements = report.Statements,
                    applied = report.Applied,
                });
            });
            return command;
        }

        /// <summary>Flags answer their own question; a person is asked the rest, but only when one can
        /// answer: a terminal, no <c>--json</c>, no <c>--no-input</c>.</summary>
        private MigrationPrompts Prompts(
            ParseResult parse,
            IAnsiConsole? console,
            bool allowDestructive,
            bool retryFailed,
            bool confirmRepair,
            CancellationToken cancellationToken)
        {
            var flags = MigrationPrompts.NonInteractive(allowDestructive, retryFailed, confirmRepair);
            if (console is null || !CanPrompt(parse))
                return flags;

            var person = SpectrePrompts.Create(console, cancellationToken);
            return new MigrationPrompts(
                allowDestructive ? flags.ConfirmDestructive : person.ConfirmDestructive,
                retryFailed ? flags.ChooseRecovery : person.ChooseRecovery,
                confirmRepair ? flags.ConfirmRepair : person.ConfirmRepair);
        }

        private bool CanPrompt(ParseResult parse) => interactive && !parse.GetValue(_json) && !parse.GetValue(_noInput);

        private Command GenerateCommand()
        {
            var schema = new Option<string>("--schema")
            {
                Description = "Schema file. Default: 'schema' from chetah.json. Relative to the current directory.",
                HelpName = "path",
            };
            var outDir = new Option<string>("--out")
            {
                Description = "Output directory. Default: 'generate.out' from chetah.json. Relative to the current directory.",
                HelpName = "dir",
            };
            var @namespace = new Option<string>("--namespace")
            {
                Description = "Namespace of the generated code. Default: 'generate.namespace' from chetah.json.",
                HelpName = "ns",
            };
            var layout = LayoutOption("One file per table (split) or one file (single). Default: 'generate.layout' from chetah.json.");

            var command = new Command(
                "generate",
                "Generate typed C# models from the schema file. Rewrites only files it generated before; obsolete generated "
                + "files are removed, edited ones are preserved with a warning. Exit codes: 0 done, 1 failed, 2 usage.")
            {
                schema, outDir, @namespace, layout,
            };

            SetAction(command, async (parse, console, cancellationToken) =>
            {
                var project = ChetahProject.Load(parse.GetValue(_config));
                var outputDirectory = project.OutputDirectory(parse.GetValue(outDir));
                var ns = project.Namespace(parse.GetValue(@namespace));
                var chosenLayout = project.Layout(parse.GetValue(layout));

                var outcome = await CodeGenCli.GenerateAsync(
                    project.SchemaPath(parse.GetValue(schema)), outputDirectory, ns, chosenLayout, cancellationToken);
                if (outcome.Result is not { } result)
                    return Outcome.Failed(outcome.ExitCode, outcome.Error ?? "Generation failed.");

                var layoutName = GeneratedOutput.LayoutName(chosenLayout);
                if (console is not null)
                {
                    // Same text as the standalone generator, so its users see no difference.
                    output.WriteLine($"Generated {result.Written.Count} file(s) in {outputDirectory} ({layoutName} layout, namespace {ns})");
                    foreach (var path in result.Written)
                        output.WriteLine($"  {path}");
                    if (result.Deleted.Count > 0)
                    {
                        output.WriteLine($"Removed {result.Deleted.Count} obsolete file(s):");
                        foreach (var path in result.Deleted)
                            output.WriteLine($"  {path}");
                    }

                    foreach (var path in result.Preserved)
                        error.WriteLine($"Preserved '{path}': it is no longer generated but is not marked as generated.");
                }

                return Outcome.Ok(new
                {
                    outputDirectory,
                    @namespace = ns,
                    layout = layoutName,
                    written = result.Written,
                    deleted = result.Deleted,
                    preserved = result.Preserved,
                });
            });
            return command;
        }

        /// <summary>Validated by <see cref="ChetahProject"/> like the config value, so both report the
        /// same message.</summary>
        private static Option<string> LayoutOption(string description) => new("--layout")
        {
            Description = description,
            HelpName = "split|single",
        };

        /// <summary>Root and <c>config</c> do nothing by themselves: show their help on stderr and
        /// exit 2, so a script that forgot the subcommand fails.</summary>
        private void SetGroupAction(Command command) =>
            SetAction(command, async (parse, console, cancellationToken) =>
            {
                if (console is null)
                    return Outcome.Failed(ExitCodes.Usage, "A command is required. Run with --help to list them.");

                await InvokeAsync(_root.Parse([.. CommandPath(parse.CommandResult), "--help"]), error, cancellationToken);
                return new Outcome(ExitCodes.Usage, null, [], null);
            });

        /// <summary>The same invocation with a different command path, keeping the global options
        /// (which only the root can parse). Used by <c>migrate</c> to run its own <c>diff</c>.</summary>
        private ParseResult WithGlobals(ParseResult parse, params string[] path)
        {
            var args = new List<string>();
            if (parse.GetValue(_json))
                args.Add("--json");
            if (parse.GetValue(_config) is { } config)
            {
                args.Add("--config");
                args.Add(config);
            }

            if (parse.GetValue(_noInput))
                args.Add("--no-input");
            args.AddRange(path);
            return _root.Parse(args);
        }

        /// <summary>Runs <paramref name="handler"/> and reports its outcome: the envelope in
        /// <c>--json</c> mode, otherwise an <c>error:</c> line. Expected failures become exit codes
        /// here; anything else is a bug and propagates.</summary>
        private void SetAction(Command command, Handler handler) =>
            command.SetAction(async (parse, cancellationToken) =>
            {
                var json = parse.GetValue(_json);
                Outcome outcome;
                try
                {
                    outcome = await handler(parse, json ? null : CreateConsole(CanPrompt(parse)), cancellationToken);
                }
                catch (ChetahException exception)
                {
                    outcome = Outcome.Failed(exception.ExitCode, exception.Message);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    outcome = Outcome.Failed(ExitCodes.Canceled, "Canceled.");
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    outcome = Outcome.Failed(ExitCodes.Failed, exception.Message);
                }

                return Report(CommandName(parse.CommandResult), outcome, json);
            });

        private int Report(string? command, Outcome outcome, bool json)
        {
            if (json)
            {
                var envelope = new Envelope(command, outcome.ExitCode == ExitCodes.Ok, outcome.ExitCode, outcome.Error, outcome.Messages, outcome.Data);
                output.WriteLine(JsonSerializer.Serialize(envelope, JsonOptions));
            }
            else if (outcome.Error is not null)
            {
                error.WriteLine($"error: {outcome.Error}");
            }

            return outcome.ExitCode;
        }

        /// <summary>Colors only where they can show: detection turns ANSI off for redirected output and
        /// for <c>NO_COLOR</c>.</summary>
        private IAnsiConsole CreateConsole(bool canPrompt)
        {
            var console = AnsiConsole.Create(new AnsiConsoleSettings
            {
                Out = new AnsiConsoleOutput(output),
                Ansi = AnsiSupport.Detect,
                ColorSystem = ColorSystemSupport.Detect,
                Interactive = canPrompt ? InteractionSupport.Yes : InteractionSupport.No,
            });

            // A file or pipe has no width; wrapping would split SQL lines that scripts compare.
            if (!console.Profile.Out.IsTerminal)
                console.Profile.Width = 4096;
            return console;
        }

        /// <summary>Subcommand names below the root, e.g. <c>config set</c>.</summary>
        private static List<string> CommandPath(CommandResult result)
        {
            var names = new List<string>();
            for (SymbolResult? current = result; current is CommandResult command && command.Command is not RootCommand; current = current.Parent)
                names.Insert(0, command.Command.Name);
            return names;
        }

        private static string? CommandName(CommandResult result) =>
            CommandPath(result) is { Count: > 0 } path ? string.Join(" ", path) : null;
    }
}

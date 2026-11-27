using System.Text;
using Chetah.CodeGen;
using Chetah.Db;

namespace Chetah.Cli.Services;

internal enum MigrationCommand
{
    Diff,
    Apply,
    Repair,
}

/// <summary>Fully resolved inputs: paths are absolute and the connection string is known.</summary>
internal sealed record MigrationRequest(
    MigrationCommand Command,
    string SchemaPath,
    string MigrationsDirectory,
    string ConnectionString,
    bool Check = false,
    IReadOnlyList<string>? DropAdd = null,
    string? Provider = null);

/// <summary>The decisions a run may need from a person. Each receives the run's log writer so a
/// prompt (or a refusal) appears in order with the runner's own messages.
/// <para><see cref="ConfirmDestructive"/>: true accepts the listed destructive statements.
/// <see cref="ChooseRecovery"/>: what to do with a migration that previously failed (id, error);
/// null refuses and prints the explicit recovery command. <see cref="ConfirmRepair"/>: true replaces
/// the failed migration (id) with the plan just printed.</para></summary>
internal sealed record MigrationPrompts(
    Func<TextWriter, IReadOnlyList<PlannedStatement>, bool> ConfirmDestructive,
    Func<TextWriter, string, string, PendingMigrationAction?> ChooseRecovery,
    Func<TextWriter, string, bool> ConfirmRepair)
{
    /// <summary>Answers from flags, never from input: CI, <c>--json</c> and redirected terminals.</summary>
    public static MigrationPrompts NonInteractive(bool allowDestructive, bool retryFailed, bool confirmRepair) => new(
        (log, statements) =>
        {
            if (allowDestructive)
                return true;

            log.WriteLine("Destructive changes require confirmation:");
            foreach (var statement in statements)
                log.WriteLine($"  - {statement.Sql};  ({statement.Reason})");
            log.WriteLine("Refusing without --allow-destructive in a non-interactive run.");
            return false;
        },
        (log, _, _) =>
        {
            if (retryFailed)
                return PendingMigrationAction.Retry;

            log.WriteLine("Pass --retry-failed to replay the recorded migration, or run 'chetah migrate repair --yes' to replace it.");
            return null;
        },
        (log, _) =>
        {
            if (confirmRepair)
                return true;

            log.WriteLine("Refusing to repair without --yes in a non-interactive run.");
            return false;
        });
}

/// <param name="Messages">The runner's log, one entry per line, without colors.</param>
/// <param name="Error">Set when the run ended in an exception (database, I/O, lock); the log may
/// still hold what happened before it.</param>
internal sealed record MigrationResult(
    int ExitCode,
    string? Error,
    IReadOnlyList<string> Messages,
    MigrationReport Report);

/// <summary>Runs <c>diff</c>, <c>apply</c> and <c>repair</c> through <see cref="MigrationRunner"/>
/// for every front end. Safety gates, locking and recovery stay in the runner; this type only
/// collects the log, maps exceptions and exit codes.</summary>
internal static class MigrationService
{
    /// <param name="live">Receives the log as it is written (human CLI, TUI); null to only collect it.</param>
    /// <exception cref="ChetahException">The schema file is missing or the request is contradictory.</exception>
    public static async Task<MigrationResult> RunAsync(
        MigrationRequest request,
        MigrationPrompts prompts,
        TextWriter? live = null,
        CancellationToken cancellationToken = default)
    {
        if (request.Check && request.Command != MigrationCommand.Diff)
            throw new ChetahException("--check is only valid with diff; apply and repair write migrations by definition.");

        if (!File.Exists(request.SchemaPath))
            throw new ChetahException($"Schema file not found: {request.SchemaPath}");

        var log = new LogWriter(live);
        var report = new MigrationReport();
        var providerName = request.Provider ?? InferProvider(request.ConnectionString)
            ?? throw new ChetahException(
                "Cannot tell the database provider from the connection string. "
                + "Set \"provider\" in chetah.json ('postgres' or 'sqlite') or pass --provider.");
        var provider = CreateProvider(request.ConnectionString, providerName);

        try
        {
            var parsed = SchemaParser.Parse(await File.ReadAllTextAsync(request.SchemaPath, cancellationToken));
            if (parsed.Error is not null)
                return Failed($"Error in {request.SchemaPath}: {parsed.Error}");

            var runner = new MigrationRunner(
                provider,
                request.SchemaPath,
                request.MigrationsDirectory,
                log,
                operations => prompts.ConfirmDestructive(log, operations.Select(ToPlanned).ToArray()),
                new HashSet<string>(request.DropAdd ?? [], StringComparer.Ordinal),
                request.Check,
                (entry, failure) => prompts.ChooseRecovery(log, entry.Id, failure.Error),
                entry => prompts.ConfirmRepair(log, entry.Id),
                report,
                // Without input only --yes can confirm the replacement, so the hint carries it.
                "chetah migrate repair --yes");

            var exit = request.Command switch
            {
                MigrationCommand.Diff => await runner.DiffAsync(parsed.Schema!, cancellationToken),
                MigrationCommand.Repair => await runner.RepairAsync(parsed.Schema!, cancellationToken),
                _ => await runner.ApplyAsync(parsed.Schema!, cancellationToken),
            };

            if (request.Check && exit == ExitCodes.Failed && report.ChangesPending)
                exit = ExitCodes.ChangesPending;

            return new MigrationResult(exit, null, log.Lines(), report);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new MigrationResult(ExitCodes.Canceled, "Canceled.", log.Lines(), report);
        }
        catch (Exception exception) when (provider.Errors.IsDatabaseError(exception))
        {
            return Failed($"Database error: {exception.Message}");
        }
        catch (InvalidOperationException exception)
        {
            return Failed(exception.Message);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Failed($"I/O error: {exception.Message}");
        }
        catch (Exception exception) when (provider.Errors.IsInvalidConnectionString(exception))
        {
            // The provider rejects a malformed connection string with ArgumentException before connecting.
            return new MigrationResult(ExitCodes.Usage, $"Invalid connection string: {exception.Message}", log.Lines(), report);
        }

        MigrationResult Failed(string error) => new(ExitCodes.Failed, error, log.Lines(), report);
    }

    /// <summary>The provider's migration implementation.</summary>
    internal static IMigrationProvider CreateProvider(string connectionString, string provider) => provider switch
    {
        ChetahConfig.Sqlite => new SqliteMigrationProvider(connectionString),
        ChetahConfig.Postgres => new PostgresMigrationProvider(connectionString),
        _ => throw new ChetahException($"Unknown provider '{provider}'. Use '{ChetahConfig.Postgres}' or '{ChetahConfig.Sqlite}'."),
    };

    /// <summary>The provider a connection string names, or null when it names neither: SQLite for
    /// <c>Data Source=</c>/<c>DataSource=</c>/<c>Filename=</c> or a bare <c>*.db</c>/<c>*.sqlite</c>/
    /// <c>*.sqlite3</c>/<c>*.db3</c> path, PostgreSQL for <c>Host=</c>/<c>Server=</c> or a
    /// <c>postgres://</c>/<c>postgresql://</c> URL.</summary>
    internal static string? InferProvider(string connectionString)
    {
        var text = connectionString.Trim();
        if (text.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
            return ChetahConfig.Postgres;

        if (text.Contains('='))
        {
            if (text.StartsWith("Data Source=", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("DataSource=", StringComparison.OrdinalIgnoreCase)
                || text.StartsWith("Filename=", StringComparison.OrdinalIgnoreCase))
                return ChetahConfig.Sqlite;

            return text.Contains("Host=", StringComparison.OrdinalIgnoreCase)
                || text.Contains("Server=", StringComparison.OrdinalIgnoreCase)
                    ? ChetahConfig.Postgres
                    : null;
        }

        return text.EndsWith(".db", StringComparison.OrdinalIgnoreCase)
            || text.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase)
            || text.EndsWith(".sqlite3", StringComparison.OrdinalIgnoreCase)
            || text.EndsWith(".db3", StringComparison.OrdinalIgnoreCase)
                ? ChetahConfig.Sqlite
                : null;
    }

    private static PlannedStatement ToPlanned(Operation operation) =>
        new(operation.Statement, operation.Destructive, operation.Reason,
            operation.Blocked ? MigrationReport.Refusal(operation) : null);

    /// <summary>Collects everything written and forwards it to an optional live writer.</summary>
    private sealed class LogWriter(TextWriter? live) : TextWriter
    {
        private readonly StringBuilder _buffer = new();

        public override Encoding Encoding => Encoding.UTF8;

        public override void Write(char value)
        {
            _buffer.Append(value);
            live?.Write(value);
        }

        public override void Write(string? value)
        {
            _buffer.Append(value);
            live?.Write(value);
        }

        public override void Write(char[] buffer, int index, int count)
        {
            _buffer.Append(buffer, index, count);
            live?.Write(buffer, index, count);
        }

        public override void Flush() => live?.Flush();

        public IReadOnlyList<string> Lines()
        {
            var lines = _buffer.ToString().ReplaceLineEndings("\n").Split('\n').ToList();
            while (lines.Count > 0 && lines[^1].Length == 0)
                lines.RemoveAt(lines.Count - 1);
            return lines;
        }
    }
}

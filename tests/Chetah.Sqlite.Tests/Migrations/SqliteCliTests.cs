using Chetah.Cli.Commands;
using Chetah.Cli.Services;

namespace Chetah.Sqlite.Tests.Migrations;

/// <summary>The migration front end picks the SQLite provider from the connection string.</summary>
public sealed class SqliteCliTests : IDisposable
{
    private readonly SqliteWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private const string Schema = """
        { "$schema": "./chetah.schema.json", "tables": { "users": { "columns": {
            "id": { "type": "integer", "primaryKey": true, "identity": true },
            "email": { "type": "text", "nullable": false },
            "created_at": { "type": "timestamptz", "nullable": false, "default": { "sql": "now()" } } } } } }
        """;

    private static readonly MigrationPrompts Refuse = MigrationPrompts.NonInteractive(false, false, false);

    private MigrationRequest Request(MigrationCommand command, bool check = false, string? connection = null) =>
        new(command, _workspace.SchemaPath, _workspace.MigrationsDirectory, connection ?? _workspace.ConnectionString, check);

    [Theory]
    [InlineData("Data Source=app.db", "sqlite")]
    [InlineData("data source=:memory:", "sqlite")]
    [InlineData("Filename=/tmp/x.db;Mode=ReadWriteCreate", "sqlite")]
    [InlineData("/tmp/x.sqlite", "sqlite")]
    [InlineData("app.db", "sqlite")]
    [InlineData("Host=localhost;Database=app;Username=u", "postgres")]
    [InlineData("Server=localhost;Database=app.db", "postgres")]
    [InlineData("postgres://u@localhost/app", "postgres")]
    [InlineData("postgresql://u@localhost/app", "postgres")]
    [InlineData("mystery", null)]
    public void Chooses_the_provider_from_the_connection_string(string connection, string? provider) =>
        Assert.Equal(provider, MigrationService.InferProvider(connection));

    [Fact]
    public async Task Service_diffs_applies_and_confirms_against_a_sqlite_file()
    {
        _workspace.Schema(Schema);

        var check = await MigrationService.RunAsync(Request(MigrationCommand.Diff, check: true), Refuse);
        Assert.Equal(ExitCodes.ChangesPending, check.ExitCode);
        Assert.Contains(check.Report.Statements, statement => statement.Sql.StartsWith("CREATE TABLE \"users\"", StringComparison.Ordinal));
        Assert.False(File.Exists(_workspace.DbPath) && _workspace.Tables().Length > 0);

        var applied = await MigrationService.RunAsync(Request(MigrationCommand.Apply), Refuse);
        Assert.Equal(ExitCodes.Ok, applied.ExitCode);
        Assert.Single(applied.Report.Applied);
        Assert.Equal(["users"], _workspace.Tables());

        var again = await MigrationService.RunAsync(Request(MigrationCommand.Diff, check: true), Refuse);
        Assert.Equal(ExitCodes.Ok, again.ExitCode);
        Assert.False(again.Report.ChangesPending);
    }

    [Fact]
    public async Task Service_reports_a_lock_held_by_another_run_as_a_failure_not_a_crash()
    {
        _workspace.Schema(Schema);
        var holder = new Chetah.Db.SqliteMigrationProvider(_workspace.ConnectionString);
        await using var connection = await holder.OpenAsync(CancellationToken.None);
        await holder.AcquireLockAsync(connection, CancellationToken.None);

        var result = await MigrationService.RunAsync(
            Request(MigrationCommand.Apply, connection: _workspace.ConnectionString + ";Default Timeout=1"), Refuse);

        Assert.Equal(ExitCodes.Failed, result.ExitCode);
        Assert.Contains("Another migration run holds the migration lock", result.Error);
        await holder.ReleaseLockAsync(connection);
    }

    [Fact]
    public async Task Service_reports_an_unsupported_declaration_and_a_bad_connection_string()
    {
        _workspace.Schema("""{ "$schema": "./chetah.schema.json", "tables": { "t": { "columns": { "a": { "type": "jsonb" } } } } }""");
        var unsupported = await MigrationService.RunAsync(Request(MigrationCommand.Apply), Refuse);
        Assert.Equal(ExitCodes.Failed, unsupported.ExitCode);
        Assert.Contains(unsupported.Messages, line => line.Contains("'jsonb' has no SQLite storage convention", StringComparison.Ordinal));

        var invalid = await MigrationService.RunAsync(Request(MigrationCommand.Diff, connection: "Data Source=x.db;Bogus Keyword=1"), Refuse);
        Assert.Equal(ExitCodes.Usage, invalid.ExitCode);
    }

    [Fact]
    public async Task Cli_runs_diff_check_apply_and_diff_check_against_a_sqlite_file()
    {
        _workspace.Schema(Schema);
        string[] common = ["--schema", _workspace.SchemaPath, "--migrations", _workspace.MigrationsDirectory, "--connection", _workspace.ConnectionString];

        Assert.Equal(ExitCodes.ChangesPending, await RunAsync(["migrate", "diff", "--check", .. common]));
        Assert.Equal(ExitCodes.Ok, await RunAsync(["migrate", "apply", .. common]));
        Assert.Equal(ExitCodes.Ok, await RunAsync(["migrate", "diff", "--check", .. common]));
        Assert.Equal(["users"], _workspace.Tables());
        Assert.Equal(1, _workspace.Scalar<long>("SELECT count(*) FROM __chetah_migrations"));
    }

    private static async Task<int> RunAsync(string[] args) =>
        await CliApp.RunAsync(args, new StringWriter(), new StringWriter(), interactive: false, CancellationToken.None);
}

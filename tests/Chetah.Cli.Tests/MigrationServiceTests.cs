using Chetah.Cli.Services;
using Npgsql;

namespace Chetah.Cli.Tests;

public sealed class PostgresFactAttribute : FactAttribute
{
    public PostgresFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CHETAH_CONNECTION_STRING")))
            Skip = "Requires CHETAH_CONNECTION_STRING targeting a disposable PostgreSQL database.";
    }
}

/// <summary>A throwaway database and checkout per test: Chetah's internal state lives in a fixed
/// <c>chetah</c> schema, so tests cannot share a database.</summary>
internal sealed class LiveCheckout : IAsyncDisposable
{
    private readonly string _root;
    private readonly string _database = "chetah_cli_test_" + Guid.NewGuid().ToString("N");

    private LiveCheckout(string root)
    {
        _root = root;
        Directory = System.IO.Directory.CreateTempSubdirectory("chetah-cli-live-").FullName;
        ConnectionString = new NpgsqlConnectionStringBuilder(root) { Database = _database }.ConnectionString;
    }

    public string Directory { get; }

    public string ConnectionString { get; }

    public string SchemaPath => Path.Combine(Directory, "chetah-schema.json");

    public string MigrationsDirectory => Path.Combine(Directory, "migrations");

    public static async Task<LiveCheckout> CreateAsync(string schema)
    {
        var root = Environment.GetEnvironmentVariable("CHETAH_CONNECTION_STRING")!;
        var checkout = new LiveCheckout(root);
        File.WriteAllText(checkout.SchemaPath, schema);

        await using var connection = new NpgsqlConnection(root);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE DATABASE \"{checkout._database}\"", connection);
        await command.ExecuteNonQueryAsync();
        return checkout;
    }

    public MigrationRequest Request(MigrationCommand command, bool check = false) =>
        new(command, SchemaPath, MigrationsDirectory, ConnectionString, check);

    public async Task<long> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return Convert.ToInt64(await command.ExecuteScalarAsync());
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using (var connection = new NpgsqlConnection(_root))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{_database}\" WITH (FORCE)", connection);
            await command.ExecuteNonQueryAsync();
        }

        System.IO.Directory.Delete(Directory, recursive: true);
    }
}

public sealed class MigrationServiceTests
{
    internal const string UsersSchema = """
        { "tables": { "users": { "columns": {
            "id": { "type": "integer", "nullable": false },
            "name": { "type": "text" }
        } } } }
        """;

    internal const string UsersWithoutNameSchema = """
        { "tables": { "users": { "columns": {
            "id": { "type": "integer", "nullable": false }
        } } } }
        """;

    private static readonly MigrationPrompts Refuse = MigrationPrompts.NonInteractive(false, false, false);

    [PostgresFact]
    public async Task Check_reports_pending_changes_with_exit_3_and_writes_nothing()
    {
        await using var checkout = await LiveCheckout.CreateAsync(UsersSchema);

        var result = await MigrationService.RunAsync(checkout.Request(MigrationCommand.Diff, check: true), Refuse);

        Assert.Equal(ExitCodes.ChangesPending, result.ExitCode);
        Assert.Null(result.Error);
        Assert.True(result.Report.ChangesPending);
        Assert.Contains(result.Report.Statements, statement => statement.Sql.StartsWith("CREATE TABLE", StringComparison.Ordinal));
        Assert.Equal(UsersSchema, File.ReadAllText(checkout.SchemaPath));
        Assert.False(Directory.Exists(checkout.MigrationsDirectory));
    }

    [PostgresFact]
    public async Task Apply_reports_the_applied_migration_and_a_second_check_is_clean()
    {
        await using var checkout = await LiveCheckout.CreateAsync(UsersSchema);

        var applied = await MigrationService.RunAsync(checkout.Request(MigrationCommand.Apply), Refuse);
        var check = await MigrationService.RunAsync(checkout.Request(MigrationCommand.Diff, check: true), Refuse);

        Assert.Equal(ExitCodes.Ok, applied.ExitCode);
        Assert.Single(applied.Report.Applied);
        Assert.Equal(ExitCodes.Ok, check.ExitCode);
        Assert.False(check.Report.ChangesPending);
        Assert.Empty(check.Report.Statements);
    }

    [PostgresFact]
    public async Task Non_interactive_apply_refuses_a_destructive_plan_until_it_is_allowed_explicitly()
    {
        await using var checkout = await LiveCheckout.CreateAsync(UsersSchema);
        Assert.Equal(ExitCodes.Ok, (await MigrationService.RunAsync(checkout.Request(MigrationCommand.Apply), Refuse)).ExitCode);
        File.WriteAllText(checkout.SchemaPath, UsersWithoutNameSchema);

        var refused = await MigrationService.RunAsync(checkout.Request(MigrationCommand.Apply), Refuse);

        Assert.Equal(ExitCodes.Failed, refused.ExitCode);
        Assert.Empty(refused.Report.Applied);
        Assert.Contains(refused.Report.Statements, statement => statement.Destructive);
        Assert.Contains(refused.Messages, line => line.Contains("--allow-destructive", StringComparison.Ordinal));
        Assert.Equal(1, await checkout.ScalarAsync(
            "SELECT count(*) FROM information_schema.columns WHERE table_name = 'users' AND column_name = 'name'"));

        var allowed = await MigrationService.RunAsync(
            checkout.Request(MigrationCommand.Apply),
            MigrationPrompts.NonInteractive(allowDestructive: true, retryFailed: false, confirmRepair: false));

        Assert.Equal(ExitCodes.Ok, allowed.ExitCode);
        Assert.Single(allowed.Report.Applied);
        Assert.Equal(0, await checkout.ScalarAsync(
            "SELECT count(*) FROM information_schema.columns WHERE table_name = 'users' AND column_name = 'name'"));
    }

    [PostgresFact]
    public async Task A_failed_migration_is_retried_non_interactively_only_with_the_flag()
    {
        await using var checkout = await LiveCheckout.CreateAsync(UsersSchema);
        Assert.Equal(ExitCodes.Ok, (await MigrationService.RunAsync(checkout.Request(MigrationCommand.Apply), Refuse)).ExitCode);
        await checkout.ScalarAsync("INSERT INTO users (id) VALUES (1), (1) RETURNING 0");

        // A unique key over duplicate rows fails inside the transaction and rolls back.
        File.WriteAllText(checkout.SchemaPath, """
            { "tables": { "users": { "columns": {
                "id": { "type": "integer", "nullable": false, "unique": true },
                "name": { "type": "text" }
            } } } }
            """);
        var failed = await MigrationService.RunAsync(checkout.Request(MigrationCommand.Apply), Refuse);
        Assert.Equal(ExitCodes.Failed, failed.ExitCode);

        var refused = await MigrationService.RunAsync(checkout.Request(MigrationCommand.Apply), Refuse);
        Assert.Equal(ExitCodes.Failed, refused.ExitCode);
        Assert.Contains(refused.Messages, line => line.Contains("--retry-failed", StringComparison.Ordinal));
        Assert.Contains(refused.Messages, line => line.Contains("chetah migrate repair --yes --schema", StringComparison.Ordinal));
        Assert.DoesNotContain(refused.Messages, line => line.Contains("chetah-db", StringComparison.Ordinal));

        await checkout.ScalarAsync("DELETE FROM users RETURNING 0");
        var retried = await MigrationService.RunAsync(
            checkout.Request(MigrationCommand.Apply),
            MigrationPrompts.NonInteractive(allowDestructive: false, retryFailed: true, confirmRepair: false));

        Assert.Equal(ExitCodes.Ok, retried.ExitCode);
        Assert.Single(retried.Report.Applied);
    }

    [PostgresFact]
    public async Task An_unreachable_database_is_a_failure_with_an_error_not_an_exception()
    {
        await using var checkout = await LiveCheckout.CreateAsync(UsersSchema);
        var request = checkout.Request(MigrationCommand.Diff) with
        {
            ConnectionString = new NpgsqlConnectionStringBuilder(checkout.ConnectionString) { Database = "chetah_missing_" + Guid.NewGuid().ToString("N") }.ConnectionString,
        };

        var result = await MigrationService.RunAsync(request, Refuse);

        Assert.Equal(ExitCodes.Failed, result.ExitCode);
        Assert.StartsWith("Database error:", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Check_on_apply_and_a_missing_schema_are_usage_errors()
    {
        var missing = new MigrationRequest(MigrationCommand.Diff, Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".json"), "m", "Host=x");

        Assert.Equal(ExitCodes.Usage, (await Assert.ThrowsAsync<ChetahException>(
            () => MigrationService.RunAsync(missing with { Command = MigrationCommand.Apply, Check = true }, Refuse))).ExitCode);
        Assert.Equal(ExitCodes.Usage, (await Assert.ThrowsAsync<ChetahException>(
            () => MigrationService.RunAsync(missing, Refuse))).ExitCode);
    }
}

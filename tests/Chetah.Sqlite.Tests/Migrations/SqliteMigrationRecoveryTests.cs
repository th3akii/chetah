using System.Text.Json.Nodes;
using static Chetah.Sqlite.Tests.Migrations.SqliteWorkspace;

namespace Chetah.Sqlite.Tests.Migrations;

public sealed class SqliteMigrationRecoveryTests : IDisposable
{
    private readonly SqliteWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private const string Users = """
        { "$schema": "./chetah.schema.json", "tables": { "users": { "columns": {
            "id": { "type": "integer", "primaryKey": true, "identity": true },
            "email": { "type": "text", "nullable": false } } } } }
        """;

    private const string Teams = """
        { "$schema": "./chetah.schema.json", "tables": {
            "teams": { "columns": { "id": { "type": "integer", "primaryKey": true } } },
            "members": { "columns": { "id": { "type": "integer", "primaryKey": true }, "team_id": { "type": "integer" } } } } }
        """;

    private static IEnumerable<string> FailureMarkers(SqliteWorkspace workspace) =>
        Directory.GetFiles(workspace.MigrationsDirectory, "*_failed.json", SearchOption.AllDirectories);

    [Fact]
    public async Task A_failing_rebuild_rolls_back_completely_and_a_corrected_rerun_recovers()
    {
        _workspace.Schema(Users);
        await _workspace.ApplyAsync();
        _workspace.Exec("INSERT INTO users (email) VALUES ('dup@x')", "INSERT INTO users (email) VALUES ('dup@x')", "INSERT INTO users (email) VALUES ('ok@x')");
        var before = _workspace.TableSql("users");
        _workspace.Edit(root => Column(root, "users", "email")["unique"] = true);

        var failed = await _workspace.ApplyAsync();

        Assert.Equal(1, failed.Exit);
        Assert.Contains("rolled back", failed.Output);
        Assert.Contains("UNIQUE", failed.Output);
        // Nothing of the half-built rebuild survived, data and journal state are as before.
        Assert.Equal(["users"], _workspace.Tables());
        Assert.Equal(before, _workspace.TableSql("users"));
        Assert.Equal(3, _workspace.Scalar<long>("SELECT count(*) FROM users"));
        Assert.Equal(1, _workspace.Scalar<long>("SELECT count(*) FROM __chetah_migrations"));
        Assert.Single(FailureMarkers(_workspace));

        // Without confirmation the failed migration is not replayed blindly.
        var refused = await _workspace.ApplyAsync();
        Assert.Equal(1, refused.Exit);
        Assert.Contains("previously failed", refused.Output);

        _workspace.Exec("DELETE FROM users WHERE id = 2");
        var recovered = await _workspace.ApplyAsync(retryFailed: true);

        Assert.True(recovered.Exit == 0, recovered.Output);
        Assert.Contains("UNIQUE", _workspace.TableSql("users"));
        Assert.Equal(2, _workspace.Scalar<long>("SELECT count(*) FROM __chetah_migrations"));
        Assert.Empty(FailureMarkers(_workspace));
        Assert.Equal(0, (await _workspace.DiffAsync(check: true)).Exit);
    }

    [Fact]
    public async Task A_foreign_key_violation_found_before_commit_rolls_the_migration_back()
    {
        _workspace.Schema(Teams);
        await _workspace.ApplyAsync();
        _workspace.Exec("INSERT INTO members (id, team_id) VALUES (1, 99)");
        _workspace.Edit(root => root["tables"]!["members"]!["foreignKeys"] = new JsonArray(new JsonObject
        {
            ["name"] = "members_team_fk",
            ["columns"] = new JsonArray("team_id"),
            ["references"] = new JsonObject { ["table"] = "teams", ["columns"] = new JsonArray("id") },
        }));

        var failed = await _workspace.ApplyAsync();

        Assert.Equal(1, failed.Exit);
        Assert.Contains("foreign key check failed", failed.Output);
        Assert.Contains("members row 1", failed.Output);
        Assert.DoesNotContain("FOREIGN KEY", _workspace.TableSql("members"));
        Assert.Equal(["members", "teams"], _workspace.Tables());
        Assert.Equal(1, _workspace.Scalar<long>("SELECT count(*) FROM __chetah_migrations"));

        _workspace.Exec("INSERT INTO teams (id) VALUES (99)");
        var recovered = await _workspace.ApplyAsync(retryFailed: true);

        Assert.True(recovered.Exit == 0, recovered.Output);
        Assert.Contains("FOREIGN KEY", _workspace.TableSql("members"));
        Assert.Equal(1, _workspace.Scalar<long>("SELECT count(*) FROM members"));
    }

    [Fact]
    public async Task A_failure_in_a_later_statement_undoes_the_earlier_ones_of_the_same_migration()
    {
        _workspace.Schema(Users);
        await _workspace.ApplyAsync();
        _workspace.Exec("INSERT INTO users (email) VALUES ('dup@x')", "INSERT INTO users (email) VALUES ('dup@x')");
        // A new table (executes first) and a unique key the data violates (fails last).
        _workspace.Edit(root =>
        {
            Column(root, "users", "email")["unique"] = true;
            Tables(root)["extra"] = JsonNode.Parse("""{ "columns": { "id": { "type": "integer", "primaryKey": true } } }""");
        });

        var failed = await _workspace.ApplyAsync();

        Assert.Equal(1, failed.Exit);
        Assert.Equal(["users"], _workspace.Tables());

        // The corrected schema (drop the unique key) is a different plan; repair replaces the failed migration.
        _workspace.Edit(root => Column(root, "users", "email").AsObject().Remove("unique"));
        var repaired = await RepairAsync();
        Assert.Equal(0, repaired.Exit);
        Assert.Equal(["extra", "users"], _workspace.Tables());
    }

    private async Task<RunResult> RepairAsync()
    {
        var parsed = Chetah.Schemas.SchemaParser.Parse(File.ReadAllText(_workspace.SchemaPath));
        var output = new StringWriter();
        var report = new Chetah.Db.MigrationReport();
        var runner = new Chetah.Db.MigrationRunner(
            new Chetah.Db.SqliteMigrationProvider(_workspace.ConnectionString),
            _workspace.SchemaPath,
            _workspace.MigrationsDirectory,
            output,
            _ => true,
            null,
            false,
            null,
            _ => true,
            report);
        return new RunResult(await runner.RepairAsync(parsed.Schema!), output.ToString(), report);
    }

    [Fact]
    public async Task A_second_migrator_is_blocked_while_the_first_holds_the_lock_and_succeeds_after()
    {
        _workspace.Schema(Users);
        var holder = new Chetah.Db.SqliteMigrationProvider(_workspace.ConnectionString);
        await using var connection = await holder.OpenAsync(CancellationToken.None);
        await holder.AcquireLockAsync(connection, CancellationToken.None);

        var blocked = new Chetah.Db.SqliteMigrationProvider(_workspace.ConnectionString + ";Default Timeout=1");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => _workspace.ApplyAsync(provider: blocked));
        Assert.Contains("Another migration run holds the migration lock", error.Message);

        // A read-only inspection never queues behind a migration.
        var check = await _workspace.DiffAsync(check: true);
        Assert.Equal(1, check.Exit);

        await holder.ReleaseLockAsync(connection);
        var run = await _workspace.ApplyAsync();
        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(["users"], _workspace.Tables());
    }

    [Fact]
    public async Task Two_migrators_started_together_apply_the_schema_once()
    {
        _workspace.Schema(Users);

        var runs = await Task.WhenAll(
            _workspace.ApplyAsync(),
            _workspace.ApplyAsync(),
            _workspace.ApplyAsync());

        Assert.All(runs, run => Assert.True(run.Exit == 0, run.Output));
        Assert.Equal(1, _workspace.Scalar<long>("SELECT count(*) FROM __chetah_migrations"));
        Assert.Equal(["users"], _workspace.Tables());
    }
}

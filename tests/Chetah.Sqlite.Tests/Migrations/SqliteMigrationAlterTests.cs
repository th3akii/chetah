using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using static Chetah.Sqlite.Tests.Migrations.SqliteWorkspace;

namespace Chetah.Sqlite.Tests.Migrations;

public sealed class SqliteMigrationAlterTests : IDisposable
{
    private readonly SqliteWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private const string Users = """
        {
          "$schema": "./chetah.schema.json",
          "tables": {
            "users": {
              "columns": {
                "id": { "type": "integer", "primaryKey": true, "identity": true },
                "email": { "type": "text", "nullable": false },
                "name": { "type": "text", "nullable": true },
                "balance": { "type": "numeric(10,2)", "nullable": false, "default": 0 }
              },
              "indexes": [{ "name": "users_name_idx", "keys": [{ "column": "name" }] }]
            }
          }
        }
        """;

    private const string Teams = """
        {
          "$schema": "./chetah.schema.json",
          "tables": {
            "teams": { "columns": { "id": { "type": "integer", "primaryKey": true }, "name": { "type": "text" } } },
            "members": { "columns": { "id": { "type": "integer", "primaryKey": true }, "team_id": { "type": "integer" } } }
          }
        }
        """;

    private static JsonObject TeamKey(string? onDelete = null) => new()
    {
        ["name"] = "members_team_fk",
        ["columns"] = new JsonArray("team_id"),
        ["references"] = new JsonObject { ["table"] = "teams", ["columns"] = new JsonArray("id") },
        ["onDelete"] = onDelete,
    };

    private async Task SeedAsync()
    {
        _workspace.Schema(Users);
        var created = await _workspace.ApplyAsync();
        Assert.True(created.Exit == 0, created.Output);
        _workspace.Exec(
            "INSERT INTO users (email, name, balance) VALUES ('a@x', 'Ann', '12.50')",
            "INSERT INTO users (email, name, balance) VALUES ('b@x', NULL, '3.00')");
    }

    /// <summary>Applies, then proves the database now matches the schema (the re-diff is empty).</summary>
    private async Task<string> ApplyCleanlyAsync(bool destructive = false)
    {
        var run = await _workspace.ApplyAsync(destructive);
        Assert.True(run.Exit == 0, run.Output);
        var diff = await _workspace.DiffAsync(check: true);
        Assert.True(diff.Exit == 0, "re-diff not empty: " + diff.Output);
        return _workspace.MigrationSql();
    }

    [Fact]
    public async Task Adds_a_nullable_column_in_place()
    {
        await SeedAsync();
        _workspace.Edit(root => Columns(root, "users")["nick"] = new JsonObject { ["type"] = "text" });

        var sql = await ApplyCleanlyAsync();

        Assert.Contains("ALTER TABLE \"users\" ADD COLUMN \"nick\" TEXT", sql);
        Assert.DoesNotContain("__chetah_new_", sql);
        Assert.Equal(["a@x", "b@x"], _workspace.Query("SELECT email FROM users ORDER BY id"));
    }

    [Fact]
    public async Task Adds_a_not_null_column_with_a_constant_default_in_place()
    {
        await SeedAsync();
        _workspace.Edit(root => Columns(root, "users")["flag"] = new JsonObject { ["type"] = "boolean", ["nullable"] = false, ["default"] = false });

        var sql = await ApplyCleanlyAsync();

        Assert.Contains("ADD COLUMN \"flag\" BOOLEAN_INT NOT NULL DEFAULT 0", sql);
        Assert.Equal(["0", "0"], _workspace.Query("SELECT flag FROM users"));
    }

    [Fact]
    public async Task Adds_a_column_with_an_expression_default_by_rebuilding_and_keeps_the_data()
    {
        await SeedAsync();
        _workspace.Edit(root => Columns(root, "users")["seen"] = JsonNode.Parse("""{ "type": "timestamptz", "nullable": false, "default": { "sql": "now()" } }"""));

        var sql = await ApplyCleanlyAsync();

        Assert.Contains("CREATE TABLE \"__chetah_new_users\"", sql);
        Assert.Equal(["a@x", "b@x"], _workspace.Query("SELECT email FROM users ORDER BY id"));
        Assert.Matches(@"^\d{4}-", _workspace.Scalar<string>("SELECT seen FROM users WHERE id = 1")!);
        Assert.Equal(["users_name_idx"], _workspace.Query("SELECT name FROM sqlite_schema WHERE type = 'index' AND tbl_name = 'users'"));
        Assert.Equal(["users"], _workspace.Tables());
    }

    [Fact]
    public async Task Refuses_a_not_null_column_without_a_default_on_a_populated_table()
    {
        await SeedAsync();
        _workspace.Edit(root => Columns(root, "users")["must"] = new JsonObject { ["type"] = "text", ["nullable"] = false });

        var run = await _workspace.ApplyAsync();

        Assert.Equal(1, run.Exit);
        Assert.Contains("already has rows", run.Output);
        Assert.DoesNotContain("must", _workspace.TableSql("users"));
    }

    [Fact]
    public async Task Adds_a_not_null_column_without_a_default_to_an_empty_table_by_rebuilding()
    {
        _workspace.Schema(Users);
        await _workspace.ApplyAsync();
        _workspace.Edit(root => Columns(root, "users")["must"] = new JsonObject { ["type"] = "text", ["nullable"] = false });

        var sql = await ApplyCleanlyAsync();

        Assert.Contains("\"__chetah_new_users\"", sql);
        Assert.Contains("\"must\" TEXT NOT NULL", _workspace.TableSql("users"));
    }

    [Fact]
    public async Task Renames_a_column_and_a_table_in_place()
    {
        await SeedAsync();
        _workspace.Edit(root =>
        {
            Rename(Columns(root, "users"), "name", "full_name");
            root["tables"]!["users"]!["indexes"]![0]!["keys"]![0]!["column"] = "full_name";
        });
        var sql = await ApplyCleanlyAsync();
        Assert.Contains("RENAME COLUMN \"name\" TO \"full_name\"", sql);
        Assert.Equal(["Ann"], _workspace.Query("SELECT full_name FROM users WHERE full_name IS NOT NULL"));

        _workspace.Edit(root => Rename(Tables(root), "users", "members"));
        sql = await ApplyCleanlyAsync();
        Assert.Contains("RENAME TO \"members\"", sql);
        Assert.Equal(["members"], _workspace.Tables());
        Assert.Equal(2, _workspace.Scalar<long>("SELECT count(*) FROM members"));
    }

    [Fact]
    public async Task Drops_a_column_in_place_only_after_confirmation()
    {
        await SeedAsync();
        _workspace.Edit(root => Columns(root, "users").Remove("balance"));

        var refused = await _workspace.ApplyAsync();
        Assert.Equal(1, refused.Exit);
        Assert.Contains("destructive changes were not confirmed", refused.Output);
        Assert.Contains("balance", _workspace.TableSql("users"));

        var sql = await ApplyCleanlyAsync(destructive: true);
        Assert.Contains("DROP COLUMN \"balance\"", sql);
        Assert.Equal(["a@x", "b@x"], _workspace.Query("SELECT email FROM users ORDER BY id"));
    }

    [Fact]
    public async Task Rebuilds_for_a_widening_type_change_keeping_rows_and_indexes()
    {
        await SeedAsync();
        _workspace.Edit(root => Column(root, "users", "balance")["type"] = "numeric(12,2)");

        var sql = await ApplyCleanlyAsync();

        Assert.Contains("rebuild \"users\": change column \"balance\"", sql);
        Assert.Contains("NUMERIC_TEXT(12,2)", _workspace.TableSql("users"));
        Assert.Equal(["12.50", "3.00"], _workspace.Query("SELECT balance FROM users ORDER BY id"));
        Assert.Equal(["users_name_idx"], _workspace.Query("SELECT name FROM sqlite_schema WHERE type = 'index' AND tbl_name = 'users'"));
        Assert.Equal(["users"], _workspace.Tables());
    }

    [Fact]
    public async Task A_lossy_type_change_needs_confirmation_then_rebuilds()
    {
        await SeedAsync();
        _workspace.Edit(root => Column(root, "users", "email")["type"] = "integer");

        var diff = await _workspace.DiffAsync();
        Assert.Contains("can lose data", diff.Output);
        var refused = await _workspace.ApplyAsync();
        Assert.Equal(1, refused.Exit);
        Assert.Contains("\"email\" TEXT", _workspace.TableSql("users"));

        await ApplyCleanlyAsync(destructive: true);
        Assert.Contains("\"email\" INTEGER NOT NULL", _workspace.TableSql("users"));
    }

    [Fact]
    public async Task Rebuilds_for_nullability_in_both_directions()
    {
        await SeedAsync();
        _workspace.Exec("UPDATE users SET name = 'Bob' WHERE name IS NULL");
        _workspace.Edit(root => Column(root, "users", "name")["nullable"] = false);
        var sql = await ApplyCleanlyAsync();
        Assert.Contains("make column \"name\" NOT NULL", sql);
        Assert.Contains("\"name\" TEXT NOT NULL", _workspace.TableSql("users"));

        _workspace.Edit(root => Column(root, "users", "name")["nullable"] = true);
        sql = await ApplyCleanlyAsync();
        Assert.Contains("make column \"name\" nullable", sql);
        Assert.Equal(["Ann", "Bob"], _workspace.Query("SELECT name FROM users ORDER BY id"));
    }

    [Fact]
    public async Task Refuses_not_null_over_existing_nulls()
    {
        await SeedAsync();
        _workspace.Edit(root => Column(root, "users", "name")["nullable"] = false);

        var run = await _workspace.ApplyAsync();

        Assert.Equal(1, run.Exit);
        Assert.Contains("already contains NULLs", run.Output);
    }

    [Fact]
    public async Task Rebuilds_for_a_default_change_in_both_directions()
    {
        await SeedAsync();
        _workspace.Edit(root => Column(root, "users", "balance")["default"] = 5);
        var sql = await ApplyCleanlyAsync();
        Assert.Contains("set default of column \"balance\"", sql);
        _workspace.Exec("INSERT INTO users (email) VALUES ('c@x')");
        Assert.Equal("5", _workspace.Scalar<string>("SELECT balance FROM users WHERE email = 'c@x'"));

        _workspace.Edit(root => Column(root, "users", "balance").AsObject().Remove("default"));
        sql = await ApplyCleanlyAsync();
        Assert.Contains("drop default of column \"balance\"", sql);
        Assert.Equal(["12.50", "3.00", "5"], _workspace.Query("SELECT balance FROM users ORDER BY id"));
    }

    [Fact]
    public async Task Adds_and_drops_a_unique_constraint_by_rebuilding()
    {
        await SeedAsync();
        _workspace.Edit(root => Column(root, "users", "email")["unique"] = true);
        var sql = await ApplyCleanlyAsync();
        Assert.Contains("add unique constraint", sql);
        Assert.Throws<SqliteException>(() => _workspace.Exec("INSERT INTO users (email) VALUES ('a@x')"));
        Assert.Equal(2, _workspace.Scalar<long>("SELECT count(*) FROM users"));

        _workspace.Edit(root => Column(root, "users", "email").AsObject().Remove("unique"));
        sql = await ApplyCleanlyAsync(destructive: true);
        Assert.Contains("drop constraint", sql);
        _workspace.Exec("INSERT INTO users (email) VALUES ('a@x')");
    }

    [Fact]
    public async Task Adds_and_drops_a_foreign_key_by_rebuilding_and_enforces_it_afterwards()
    {
        _workspace.Schema(Teams);
        await _workspace.ApplyAsync();
        _workspace.Exec("INSERT INTO teams (id) VALUES (1)", "INSERT INTO members (id, team_id) VALUES (10, 1)");

        _workspace.Edit(root => root["tables"]!["members"]!["foreignKeys"] = new JsonArray(TeamKey("CASCADE")));
        var sql = await ApplyCleanlyAsync();
        Assert.Contains("add foreign key", sql);
        Assert.Contains("FOREIGN KEY (\"team_id\") REFERENCES \"teams\" (\"id\") ON DELETE CASCADE", _workspace.TableSql("members"));
        Assert.Throws<SqliteException>(() => _workspace.Exec("INSERT INTO members (id, team_id) VALUES (11, 99)"));
        _workspace.Exec("DELETE FROM teams WHERE id = 1");
        Assert.Equal(0, _workspace.Scalar<long>("SELECT count(*) FROM members"));

        _workspace.Exec("INSERT INTO teams (id) VALUES (2)", "INSERT INTO members (id, team_id) VALUES (12, 2)");
        _workspace.Edit(root => root["tables"]!["members"]!.AsObject().Remove("foreignKeys"));
        await ApplyCleanlyAsync(destructive: true);
        _workspace.Exec("INSERT INTO members (id, team_id) VALUES (13, 99)");
        Assert.Equal(2, _workspace.Scalar<long>("SELECT count(*) FROM members"));
    }

    [Fact]
    public async Task Rebuilding_a_parent_does_not_cascade_into_its_children()
    {
        _workspace.Schema(Teams);
        _workspace.Edit(root => root["tables"]!["members"]!["foreignKeys"] = new JsonArray(TeamKey("CASCADE")));
        await _workspace.ApplyAsync();
        _workspace.Exec("INSERT INTO teams (id, name) VALUES (1, 'a')", "INSERT INTO members (id, team_id) VALUES (10, 1)");

        _workspace.Edit(root => Column(root, "teams", "name")["nullable"] = false);
        var sql = await ApplyCleanlyAsync();

        Assert.Contains("rebuild \"teams\"", sql);
        Assert.Equal(1, _workspace.Scalar<long>("SELECT count(*) FROM members"));
        Assert.Equal(0, _workspace.Scalar<long>("SELECT count(*) FROM pragma_foreign_key_check"));
    }

    [Fact]
    public async Task Rebuilding_keeps_the_autoincrement_high_water_mark()
    {
        await SeedAsync();
        _workspace.Exec("INSERT INTO users (email) VALUES ('c@x')", "DELETE FROM users WHERE id = 3");
        _workspace.Edit(root => Column(root, "users", "balance")["type"] = "numeric(12,2)");
        await ApplyCleanlyAsync();

        _workspace.Exec("INSERT INTO users (email) VALUES ('d@x')");

        Assert.Equal(4, _workspace.Scalar<long>("SELECT max(id) FROM users"));
    }

    [Fact]
    public async Task Adds_identity_to_an_existing_column_and_drops_it_again()
    {
        _workspace.Schema("""{ "$schema": "./chetah.schema.json", "tables": { "t": { "columns": { "id": { "type": "integer", "primaryKey": true }, "v": { "type": "text" } } } } }""");
        await _workspace.ApplyAsync();
        _workspace.Exec("INSERT INTO t (id, v) VALUES (5, 'x')");

        _workspace.Edit(root => Column(root, "t", "id")["identity"] = true);
        await ApplyCleanlyAsync();
        Assert.Contains("AUTOINCREMENT", _workspace.TableSql("t"));
        _workspace.Exec("INSERT INTO t (v) VALUES ('y')");
        Assert.Equal(["5", "6"], _workspace.Query("SELECT id FROM t ORDER BY id"));

        _workspace.Edit(root => Column(root, "t", "id").AsObject().Remove("identity"));
        await ApplyCleanlyAsync();
        Assert.DoesNotContain("AUTOINCREMENT", _workspace.TableSql("t"));
    }

    [Fact]
    public async Task Changes_an_enum_by_rebuilding_with_the_new_check_and_gates_removed_labels()
    {
        _workspace.Schema("""
            { "$schema": "./chetah.schema.json", "enums": { "kind": ["a", "b"] },
              "tables": { "t": { "columns": { "id": { "type": "integer", "primaryKey": true }, "k": { "type": "kind", "nullable": false } } } } }
            """);
        await _workspace.ApplyAsync();
        _workspace.Exec("INSERT INTO t (id, k) VALUES (1, 'a')");

        _workspace.Edit(root => root["enums"]!["kind"]!.AsArray().Add("c"));
        await ApplyCleanlyAsync();
        _workspace.Exec("INSERT INTO t (id, k) VALUES (2, 'c')");

        _workspace.Edit(root => root["enums"]!["kind"]!.AsArray().RemoveAt(2));
        var diff = await _workspace.DiffAsync();
        Assert.Contains("can lose data", diff.Output);
        Assert.Equal(1, (await _workspace.ApplyAsync()).Exit);
    }
}

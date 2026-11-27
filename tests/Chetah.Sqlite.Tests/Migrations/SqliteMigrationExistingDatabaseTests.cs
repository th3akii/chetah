using System.Text.Json.Nodes;
using static Chetah.Sqlite.Tests.Migrations.SqliteWorkspace;

namespace Chetah.Sqlite.Tests.Migrations;

/// <summary>A database file Chetah did not create: read as it is, adopted without DDL, never damaged.</summary>
public sealed class SqliteMigrationExistingDatabaseTests : IDisposable
{
    private readonly SqliteWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private const string External = """
        CREATE TABLE users (id INTEGER PRIMARY KEY, email VARCHAR(255) NOT NULL UNIQUE, name TEXT DEFAULT 'anon', created TIMESTAMP);
        CREATE TABLE posts (id INTEGER PRIMARY KEY, user_id INTEGER REFERENCES users(id) ON DELETE CASCADE, body TEXT);
        CREATE INDEX posts_user ON posts(user_id);
        CREATE TABLE audit (id INTEGER, n INTEGER CHECK (n > 0));
        CREATE TABLE kv (k TEXT PRIMARY KEY, v TEXT) WITHOUT ROWID;
        CREATE VIEW user_emails AS SELECT email FROM users;
        INSERT INTO users (email) VALUES ('a@x');
        INSERT INTO posts (user_id, body) VALUES (1, 'hello');
        """;

    private const string Matching = """
        { "$schema": "./chetah.schema.json", "tables": {
          "users": { "columns": {
            "id": { "type": "integer", "primaryKey": true },
            "email": { "type": "varchar(255)", "nullable": false, "unique": true },
            "name": { "type": "text", "default": "anon" },
            "created": { "type": "timestamp" } } },
          "posts": {
            "columns": { "id": { "type": "integer", "primaryKey": true }, "user_id": { "type": "integer" }, "body": { "type": "text" } },
            "foreignKeys": [{ "name": "fk", "columns": ["user_id"], "references": { "table": "users", "columns": ["id"] }, "onDelete": "CASCADE" }],
            "indexes": [{ "name": "posts_user", "keys": [{ "column": "user_id" }] }] } } }
        """;

    [Fact]
    public async Task Reads_a_foreign_database_and_finds_no_difference_for_what_matches()
    {
        _workspace.Exec(External);
        _workspace.Schema(Matching);

        var diff = await _workspace.DiffAsync(check: true);

        Assert.True(diff.Exit == 0, diff.Output);
        Assert.Contains("No changes", diff.Output);
    }

    [Fact]
    public async Task Adopts_the_database_with_a_baseline_and_executes_no_ddl()
    {
        _workspace.Exec(External);
        _workspace.Schema(Matching);
        const string Definitions = "SELECT sql FROM sqlite_schema WHERE sql IS NOT NULL AND name NOT LIKE 'sqlite\\_%' ESCAPE '\\' AND name NOT LIKE '%chetah%' ORDER BY name";
        var before = _workspace.Query(Definitions);

        var apply = await _workspace.ApplyAsync();

        Assert.True(apply.Exit == 0, apply.Output);
        Assert.Contains("Recorded baseline", apply.Output);
        Assert.Equal(before, _workspace.Query(Definitions));
        Assert.Equal(1, _workspace.Scalar<long>("SELECT count(*) FROM __chetah_migrations"));
        Assert.Equal(1, _workspace.Scalar<long>("SELECT count(*) FROM users"));
    }

    [Fact]
    public async Task A_column_outside_the_storage_conventions_shows_up_as_a_gated_type_change()
    {
        _workspace.Exec("CREATE TABLE t (id INTEGER PRIMARY KEY, at DATETIME, price DECIMAL(10,2))");
        _workspace.Schema("""
            { "$schema": "./chetah.schema.json", "tables": { "t": { "columns": {
              "id": { "type": "integer", "primaryKey": true }, "at": { "type": "timestamptz" }, "price": { "type": "numeric(10,2)" } } } } }
            """);

        var diff = await _workspace.DiffAsync();

        Assert.Contains("datetime → timestamptz can lose data", diff.Output);
        Assert.Contains("decimal(10,2) → numeric(10, 2) can lose data", diff.Output);
        Assert.Contains("rebuild \"t\"", diff.Output);
    }

    [Fact]
    public async Task Tables_the_schema_file_cannot_express_are_never_diffed_or_dropped()
    {
        _workspace.Exec(External);
        _workspace.Schema(Matching);

        // audit (CHECK), kv (WITHOUT ROWID) and the view are not in the schema and are left alone.
        await _workspace.ApplyAsync();
        var diff = await _workspace.DiffAsync(check: true);

        Assert.Equal(0, diff.Exit);
        Assert.Equal(["audit", "kv", "posts", "users"], _workspace.Tables());
    }

    [Fact]
    public async Task Declaring_an_inexpressible_table_is_refused_with_the_reason()
    {
        _workspace.Exec(External);
        _workspace.Schema(Matching);
        _workspace.Edit(root =>
        {
            Tables(root)["audit"] = JsonNode.Parse("""{ "columns": { "id": { "type": "integer" } } }""");
            Tables(root)["kv"] = JsonNode.Parse("""{ "columns": { "k": { "type": "text", "primaryKey": true } } }""");
            Tables(root)["user_emails"] = JsonNode.Parse("""{ "columns": { "email": { "type": "text" } } }""");
        });

        var diff = await _workspace.DiffAsync();

        Assert.Contains("\"audit\" exists as a table with CHECK constraints", diff.Output);
        Assert.Contains("\"kv\" exists as a WITHOUT ROWID table", diff.Output);
        Assert.Contains("\"user_emails\" exists as a view", diff.Output);
        var apply = await _workspace.ApplyAsync();
        Assert.Equal(1, apply.Exit);
        Assert.Equal(["audit", "kv", "posts", "users"], _workspace.Tables());
    }

    [Fact]
    public async Task A_rebuild_keeps_views_that_mention_the_table()
    {
        _workspace.Exec(External);
        _workspace.Schema(Matching);
        await _workspace.ApplyAsync();
        _workspace.Edit(root => Column(root, "users", "created")["type"] = "timestamptz");

        var run = await _workspace.ApplyAsync(destructive: true);

        Assert.True(run.Exit == 0, run.Output);
        Assert.Equal(["a@x"], _workspace.Query("SELECT email FROM user_emails"));
        Assert.Equal(1, _workspace.Scalar<long>("SELECT count(*) FROM posts"));
    }

    [Fact]
    public async Task A_rebuild_that_would_drop_a_trigger_or_an_expression_index_is_refused()
    {
        _workspace.Exec(
            External,
            "CREATE TRIGGER posts_audit AFTER INSERT ON posts BEGIN SELECT 1; END",
            "CREATE INDEX posts_lower ON posts (lower(body))");
        _workspace.Schema(Matching);
        await _workspace.ApplyAsync();
        _workspace.Edit(root => Column(root, "posts", "body")["nullable"] = false);

        var apply = await _workspace.ApplyAsync();

        Assert.Equal(1, apply.Exit);
        Assert.Contains("would silently drop trigger \"posts_audit\", index \"posts_lower\"", apply.Output);
        Assert.Contains("posts_audit", string.Join(",", _workspace.Query("SELECT name FROM sqlite_schema WHERE type = 'trigger'")));
    }

    [Fact]
    public async Task Dropping_a_table_that_owns_a_trigger_is_refused()
    {
        _workspace.Exec(External, "CREATE TRIGGER posts_audit AFTER INSERT ON posts BEGIN SELECT 1; END");
        _workspace.Schema(Matching);
        await _workspace.ApplyAsync();
        _workspace.Edit(root => Tables(root).Remove("posts"));

        var apply = await _workspace.ApplyAsync(destructive: true);

        Assert.Equal(1, apply.Exit);
        Assert.Contains("trigger \"posts_audit\"", apply.Output);
        Assert.Contains("posts", _workspace.Tables());
    }

    [Fact]
    public async Task A_missing_database_file_diffs_as_empty()
    {
        _workspace.Schema(Matching);

        var diff = await _workspace.DiffAsync(check: true);

        Assert.Equal(1, diff.Exit);
        Assert.Contains("CREATE TABLE \"users\"", diff.Output);
    }
}

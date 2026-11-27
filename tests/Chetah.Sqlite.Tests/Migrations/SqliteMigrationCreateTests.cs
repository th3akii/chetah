using Microsoft.Data.Sqlite;

namespace Chetah.Sqlite.Tests.Migrations;

public sealed class SqliteMigrationCreateTests : IDisposable
{
    private readonly SqliteWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    internal const string EverySupportedType = """
        {
          "$schema": "./chetah.schema.json",
          "enums": { "status": ["active", "banned", "it's"] },
          "tables": {
            "users": {
              "columns": {
                "id": { "type": "bigint", "primaryKey": true, "identity": true },
                "email": { "type": "varchar(100)", "nullable": false, "unique": true },
                "status": { "type": "status", "nullable": false, "default": "active" },
                "maybe_status": { "type": "status" },
                "balance": { "type": "numeric(10,2)", "nullable": false, "default": 0 },
                "ratio": { "type": "numeric" },
                "token": { "type": "uuid", "default": { "sql": "gen_random_uuid()" } },
                "active": { "type": "boolean", "nullable": false, "default": true },
                "created_at": { "type": "timestamptz", "nullable": false, "default": { "sql": "now()" } },
                "birthday": { "type": "timestamp(3)" },
                "score": { "type": "double precision" },
                "weight": { "type": "real", "default": 1.5 },
                "avatar": { "type": "bytea" },
                "age": { "type": "smallint", "default": 18 },
                "code": { "type": "char(3)" },
                "title": { "type": "text", "default": "n/a" }
              },
              "indexes": [{ "name": "users_title_idx", "keys": [{ "column": "title" }] }]
            },
            "posts": {
              "columns": {
                "id": { "type": "integer", "primaryKey": true },
                "user_id": { "type": "bigint", "nullable": false },
                "body": { "type": "text" }
              },
              "foreignKeys": [{
                "name": "posts_user_fk",
                "columns": ["user_id"],
                "references": { "table": "users", "columns": ["id"] },
                "onDelete": "CASCADE"
              }],
              "indexes": [{ "name": "posts_user_idx", "keys": [{ "column": "user_id" }], "unique": false }]
            }
          }
        }
        """;

    [Fact]
    public async Task Creates_every_supported_type_and_the_second_diff_is_empty()
    {
        _workspace.Schema(EverySupportedType);

        var apply = await _workspace.ApplyAsync();

        Assert.True(apply.Exit == 0, apply.Output);
        Assert.Equal(["posts", "users"], _workspace.Tables());

        // Declared types give the intended affinity and read back as the logical type.
        var sql = _workspace.TableSql("users");
        Assert.Contains("\"id\" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT", sql);
        Assert.Contains("\"balance\" NUMERIC_TEXT(10,2) NOT NULL DEFAULT '0'", sql);
        Assert.Contains("\"created_at\" timestamptz NOT NULL DEFAULT CURRENT_TIMESTAMP", sql);
        Assert.Contains("\"birthday\" timestamp,", sql);
        Assert.Contains("\"active\" BOOLEAN_INT NOT NULL DEFAULT 1", sql);
        Assert.Contains("\"status\" TEXT NOT NULL DEFAULT 'active' CHECK (\"status\" IN ('active', 'banned', 'it''s'))", sql);
        Assert.Contains("\"token\" UUID_TEXT DEFAULT (lower(hex(randomblob(4)))", sql);

        var again = await _workspace.DiffAsync(check: true);
        Assert.True(again.Exit == 0, again.Output);
        Assert.Contains("No changes", again.Output);

        var second = await _workspace.ApplyAsync();
        Assert.Equal(0, second.Exit);
        Assert.Contains("in sync", second.Output);
    }

    [Fact]
    public async Task Defaults_produce_the_storage_format_the_runtime_reads()
    {
        _workspace.Schema(EverySupportedType);
        await _workspace.ApplyAsync();

        _workspace.Exec("INSERT INTO users (email) VALUES ('a@x')");

        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}$", _workspace.Scalar<string>("SELECT created_at FROM users")!);
        Assert.Matches(@"^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$", _workspace.Scalar<string>("SELECT token FROM users")!);
        Assert.Equal("text", _workspace.Scalar<string>("SELECT typeof(balance) FROM users"));
        Assert.Equal("integer", _workspace.Scalar<string>("SELECT typeof(active) FROM users"));
        Assert.Equal("1", _workspace.Scalar<string>("SELECT id FROM users"));
    }

    [Fact]
    public async Task Records_journal_state_and_identities()
    {
        _workspace.Schema(EverySupportedType);

        var apply = await _workspace.ApplyAsync();

        var journal = File.ReadAllText(Path.Combine(_workspace.MigrationsDirectory, "_journal.json"));
        Assert.Contains("create_users_plus_", journal);
        Assert.Equal(1, _workspace.Scalar<long>("SELECT count(*) FROM __chetah_migrations"));
        Assert.Equal(apply.Report.Applied.Single(), _workspace.Scalar<string>("SELECT name FROM __chetah_migrations"));
        Assert.Equal(2, _workspace.Scalar<long>("SELECT count(*) FROM __chetah_objects WHERE kind = 'table'"));
        Assert.Equal(19, _workspace.Scalar<long>("SELECT count(*) FROM __chetah_objects WHERE kind = 'column'"));
        Assert.Contains("\"$id\"", File.ReadAllText(_workspace.SchemaPath));
        // The metadata tables stay out of the catalog.
        Assert.DoesNotContain("__chetah", string.Join(",", _workspace.Tables()));
    }

    [Fact]
    public async Task Foreign_keys_are_enforced_once_the_migration_is_done()
    {
        _workspace.Schema(EverySupportedType);
        await _workspace.ApplyAsync();

        _workspace.Exec("INSERT INTO users (email) VALUES ('a@x')", "INSERT INTO posts (id, user_id) VALUES (1, 1)");

        var orphan = Assert.Throws<SqliteException>(() => _workspace.Exec("INSERT INTO posts (id, user_id) VALUES (2, 99)"));
        Assert.Contains("FOREIGN KEY", orphan.Message);
        _workspace.Exec("DELETE FROM users");
        Assert.Equal(0, _workspace.Scalar<long>("SELECT count(*) FROM posts"));
    }

    [Fact]
    public async Task Enum_check_rejects_a_label_the_schema_does_not_declare()
    {
        _workspace.Schema(EverySupportedType);
        await _workspace.ApplyAsync();

        var invalid = Assert.Throws<SqliteException>(() => _workspace.Exec("INSERT INTO users (email, status) VALUES ('a@x', 'gone')"));
        Assert.Contains("CHECK", invalid.Message);
    }

    [Fact]
    public async Task Diff_is_read_only_and_writes_no_internal_tables()
    {
        _workspace.Schema(EverySupportedType);

        var diff = await _workspace.DiffAsync(check: true);

        Assert.Equal(1, diff.Exit);
        Assert.Contains("CREATE TABLE \"users\"", diff.Output);
        Assert.Empty(_workspace.Tables());
        Assert.Equal(0, _workspace.Scalar<long>("SELECT count(*) FROM sqlite_schema"));
    }

    [Fact]
    public async Task A_declared_table_without_identity_keeps_integer_primary_key_semantics()
    {
        _workspace.Schema("""{ "tables": { "t": { "columns": { "id": { "type": "integer", "primaryKey": true }, "v": { "type": "text" } } } } }""");
        await _workspace.ApplyAsync();

        _workspace.Exec("INSERT INTO t (v) VALUES ('a')");

        Assert.Equal("1", _workspace.Scalar<string>("SELECT id FROM t"));
        var again = await _workspace.DiffAsync(check: true);
        Assert.Equal(0, again.Exit);
    }

    [Fact]
    public async Task Migrates_a_shared_in_memory_database_while_a_connection_keeps_it_alive()
    {
        _workspace.ConnectionString = $"Data Source=chetah_mem_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        await using var keepAlive = new SqliteConnection(_workspace.ConnectionString);
        await keepAlive.OpenAsync();
        _workspace.Schema(EverySupportedType);

        var apply = await _workspace.ApplyAsync();

        Assert.True(apply.Exit == 0, apply.Output);
        await using var command = keepAlive.CreateCommand();
        command.CommandText = "SELECT count(*) FROM sqlite_schema WHERE type = 'table' AND name IN ('users', 'posts')";
        Assert.Equal(2L, await command.ExecuteScalarAsync());
        Assert.Equal(0, (await _workspace.DiffAsync(check: true)).Exit);
    }
}

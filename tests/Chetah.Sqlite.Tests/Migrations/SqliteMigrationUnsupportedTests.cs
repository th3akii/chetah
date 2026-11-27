namespace Chetah.Sqlite.Tests.Migrations;

/// <summary>Every declaration SQLite cannot honour is refused with its path before anything is written.</summary>
public sealed class SqliteMigrationUnsupportedTests : IDisposable
{
    private readonly SqliteWorkspace _workspace = new();

    public void Dispose() => _workspace.Dispose();

    private static string Table(string column, string extra = "") =>
        $$"""{ "$schema": "./chetah.schema.json", {{extra}} "tables": { "t": { "columns": { "id": { "type": "integer", "primaryKey": true }, "c": {{column}} } } } }""";

    public static TheoryData<string, string> Cases => new()
    {
        { Table("""{ "type": "integer[]" }"""), "tables.t.columns.c.type: 'int4[]' has no SQLite storage convention" },
        { Table("""{ "type": "jsonb" }"""), "'jsonb' has no SQLite storage convention" },
        { Table("""{ "type": "json" }"""), "'json' has no SQLite storage convention" },
        { Table("""{ "type": "date" }"""), "'date' has no SQLite storage convention" },
        { Table("""{ "type": "time" }"""), "'time' has no SQLite storage convention" },
        { Table("""{ "type": "interval" }"""), "'interval' has no SQLite storage convention" },
        { Table("""{ "type": "citext" }"""), "'citext' has no SQLite storage convention" },
        { Table("""{ "type": "integer", "generated": { "expression": "id + 1" } }"""), "tables.t.columns.c.generated: generated column expressions are PostgreSQL SQL" },
        { Table("""{ "type": "integer", "identity": true }"""), "tables.t.columns.c.identity: SQLite can only generate values for an integer column that is the table's sole primary key" },
        { Table("""{ "type": "text", "default": { "sql": "now()" } }"""), "default now() has no exact SQLite equivalent for a text column" },
        { Table("""{ "type": "integer", "default": { "sql": "random()" } }"""), "default random() has no exact SQLite equivalent" },
        { Table("""{ "type": "uuid", "default": "not-a-uuid" }"""), "is not a valid uuid value on SQLite" },
        { Table("""{ "type": "text" }""", "\"sequences\": { \"s\": {} },"), "sequences.s: SQLite has no sequences" },
        { Table("""{ "type": "text" }""", "\"views\": { \"v\": { \"query\": \"SELECT 1\" } },"), "views.v: view queries are PostgreSQL SQL" },
        { Table("""{ "type": "text" }""", "\"materializedViews\": { \"m\": { \"query\": \"SELECT 1\" } },"), "materializedViews.m: SQLite has no materialized views" },
        { Table("""{ "type": "text" }""", "\"enums\": { \"kind\": { \"values\": [\"a\"], \"schema\": \"app\" } },"), "enums.kind: SQLite has no schemas" },
    };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Refuses_the_declaration_and_writes_nothing(string schema, string expected)
    {
        _workspace.Schema(schema);

        var apply = await _workspace.ApplyAsync();
        var diff = await _workspace.DiffAsync();

        Assert.Equal(1, apply.Exit);
        Assert.Contains("cannot manage", apply.Output);
        Assert.Contains(expected, apply.Output);
        Assert.Equal(1, diff.Exit);
        Assert.Contains(expected, diff.Output);
        Assert.Empty(_workspace.Tables());
        Assert.False(Directory.Exists(_workspace.MigrationsDirectory));
        Assert.Equal(0, _workspace.Scalar<long>("SELECT count(*) FROM sqlite_schema"));
    }

    public static TheoryData<string, string> TableCases => new()
    {
        { """{ "checks": [{ "name": "chk", "expression": "id > 0" }],""", "check constraint 'chk' is PostgreSQL SQL" },
        { """{ "schema": "app",""", "SQLite has no schemas" },
        { """{ "unique": [{ "columns": ["c"], "nullsNotDistinct": true }],""", "NULLS NOT DISTINCT is not supported by SQLite" },
        { """{ "indexes": [{ "name": "i", "keys": [{ "column": "c", "direction": "desc" }] }],""", "uses expressions, ordering or operator classes" },
        { """{ "indexes": [{ "name": "i", "keys": [{ "column": "c" }], "where": "c IS NOT NULL" }],""", "is partial" },
        { """{ "indexes": [{ "name": "i", "keys": [{ "column": "c" }], "method": "gin" }],""", "access method 'gin'" },
        { """{ "indexes": [{ "name": "i", "keys": [{ "column": "c" }], "include": ["id"] }],""", "covering columns" },
        { """{ "foreignKeys": [{ "columns": ["c"], "references": { "table": "t", "columns": ["id"] }, "deferrable": true }],""", "deferrable foreign keys cannot be read back" },
        { """{ "foreignKeys": [{ "columns": ["c"], "references": { "table": "t", "columns": ["id"] }, "match": "FULL" }],""", "MATCH FULL is parsed but not enforced" },
    };

    [Theory]
    [MemberData(nameof(TableCases))]
    public async Task Refuses_table_level_features_and_writes_nothing(string tableHead, string expected)
    {
        _workspace.Schema($$"""{ "$schema": "./chetah.schema.json", "tables": { "t": {{tableHead}} "columns": { "id": { "type": "integer", "primaryKey": true }, "c": { "type": "integer" } } } } }""");

        var apply = await _workspace.ApplyAsync();

        Assert.Equal(1, apply.Exit);
        Assert.Contains(expected, apply.Output);
        Assert.Empty(_workspace.Tables());
    }

    [Fact]
    public async Task Refuses_an_identity_that_is_not_the_whole_primary_key_and_non_shorthand_identity()
    {
        _workspace.Schema("""
            { "$schema": "./chetah.schema.json", "tables": {
              "a": { "columns": { "x": { "type": "integer", "identity": true }, "y": { "type": "integer" } }, "primaryKey": { "columns": ["x", "y"] } },
              "b": { "columns": { "x": { "type": "integer", "primaryKey": true, "identity": { "generation": "ALWAYS" } } } } } }
            """);

        var apply = await _workspace.ApplyAsync();

        Assert.Equal(1, apply.Exit);
        Assert.Contains("tables.a.columns.x.identity: SQLite can only generate values", apply.Output);
        Assert.Contains("tables.b.columns.x.identity: only \"identity\": true is migrated", apply.Output);
    }

    [Fact]
    public async Task Refuses_reserved_table_names()
    {
        _workspace.Schema("""
            { "$schema": "./chetah.schema.json", "tables": {
              "__chetah_x": { "columns": { "id": { "type": "integer", "primaryKey": true } } },
              "sqlite_y": { "columns": { "id": { "type": "integer", "primaryKey": true } } } } }
            """);

        var apply = await _workspace.ApplyAsync();

        Assert.Equal(1, apply.Exit);
        Assert.Contains("tables.__chetah_x: names starting with", apply.Output);
        Assert.Contains("tables.sqlite_y: names starting with", apply.Output);
    }

    [Fact]
    public async Task Unsupported_declarations_are_all_reported_in_one_run()
    {
        _workspace.Schema("""
            { "$schema": "./chetah.schema.json", "sequences": { "s": {} }, "views": { "v": { "query": "SELECT 1" } },
              "tables": { "t": { "columns": { "id": { "type": "integer", "primaryKey": true }, "a": { "type": "jsonb" }, "b": { "type": "text[]" } } } } }
            """);

        var apply = await _workspace.ApplyAsync();

        Assert.Equal(1, apply.Exit);
        foreach (var fragment in new[] { "sequences.s", "views.v", "columns.a.type", "columns.b.type" })
            Assert.Contains(fragment, apply.Output);
    }
}

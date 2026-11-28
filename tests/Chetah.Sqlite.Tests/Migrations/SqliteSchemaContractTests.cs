using System.Text.Json.Nodes;
using Chetah.Schemas;
using Chetah.Db;
using Json.Schema;

namespace Chetah.Sqlite.Tests.Migrations;

/// <summary>Keeps the editor contract in step with the tool: a document is valid against
/// <c>schemas/sqlite.schema.json</c> if and only if the parser and the SQLite dialect would execute
/// it, and <c>schemas/postgres.schema.json</c> keeps accepting the PostgreSQL-only declarations.</summary>
public sealed class SqliteSchemaContractTests
{
    private static readonly Lazy<JsonSchema> Sqlite = new(() => Load("sqlite.schema.json"));

    private static readonly Lazy<JsonSchema> Postgres = new(() => Load("postgres.schema.json"));

    /// <summary>Every type the SQLite provider stores, in every spelling the schema format accepts.</summary>
    private static readonly string[] SupportedTypes =
    [
        "bool", "boolean", "smallint", "int2", "integer", "int", "int4", "bigint", "int8",
        "real", "float4", "double precision", "float8",
        "numeric", "numeric(10,2)", "numeric(10, 2)", "decimal(12, 4)",
        "text", "varchar", "varchar(100)", "character varying(100)",
        "char(10)", "character(10)", "bpchar(10)",
        "uuid", "timestamp", "timestamp(3)", "timestamp without time zone",
        "timestamptz", "timestamp with time zone", "bytea",
    ];

    [Fact]
    public void Sqlite_contract_accepts_exactly_what_the_parser_and_dialect_accept()
    {
        var failures = new List<string>();
        foreach (var (name, document) in Corpus())
        {
            var expected = ToolAccepts(document, out var why);
            bool actual;
            string details;
            try
            {
                (actual, details) = Evaluate(Sqlite.Value, document);
            }
            catch (System.Text.Json.JsonException exception)
            {
                failures.Add($"{name}: malformed document: {exception.Message}");
                continue;
            }

            if (expected != actual)
                failures.Add($"{name}: tool accepts={expected} ({why}), schema accepts={actual} ({details})");
        }

        Assert.Empty(failures);
    }

    [Fact]
    public void Postgres_contract_keeps_accepting_every_declaration_in_the_corpus()
    {
        var failures = new List<string>();
        foreach (var (name, document) in Corpus())
        {
            var (valid, details) = Evaluate(Postgres.Value, document);
            if (!valid)
                failures.Add($"{name}: {details}");
        }

        Assert.Empty(failures);
    }

    [Fact]
    public void Sqlite_contract_accepts_declared_enums_but_not_non_public_enum_namespaces()
    {
        const string withEnum = """
            { "$schema": "./chetah.schema.json",
              "enums": { "user_status": ["active", "banned"] },
              "tables": { "t": { "columns": { "status": { "type": "user_status" } } } } }
            """;

        Assert.True(ToolAccepts(withEnum, out _));
        Assert.True(Evaluate(Sqlite.Value, withEnum).Valid);
    }

    [Fact]
    public void A_domain_looks_like_an_enum_to_a_json_schema_but_the_dialect_still_refuses_it()
    {
        var document = TypeDocument("email_domain");

        // Documented limit: a bare name the format does not know could be a declared enum, so the
        // static schema cannot reject it; the migration run refuses it with the type named.
        Assert.False(ToolAccepts(document, out var why));
        Assert.Contains("email_domain", why, StringComparison.Ordinal);
        Assert.True(Evaluate(Sqlite.Value, document).Valid);
    }

    private static IEnumerable<(string Name, string Document)> Corpus()
    {
        foreach (var type in SupportedTypes)
            yield return ($"type {type}", TypeDocument(type));

        yield return ("index on a column", Table(
            """{ "id": { "type": "integer", "primaryKey": true }, "c": { "type": "text" } }""",
            """{ "indexes": [{ "name": "t_c_idx", "keys": [{ "column": "c", "direction": "asc" }] }] }"""));

        yield return ("simple foreign key", ForeignKeyDocument(
            """{ "columns": ["parent_id"], "references": { "table": "public.parent", "columns": ["id"] }, "match": "SIMPLE", "deferrable": false, "initiallyDeferred": false }"""));

        yield return ("identity shorthand", Table(
            """{ "id": { "type": "integer", "primaryKey": true, "identity": true } }"""));

        // ---- declarations the SQLite dialect refuses, each accepted by the PostgreSQL contract.
        foreach (var type in new[]
        {
            "text[]", "integer[]", "text[][]",
            "json", "jsonb", "date", "time", "time(3)", "timetz", "time with time zone",
            "interval", "interval(3)",
        })
        {
            yield return ($"unsupported type {type}", TypeDocument(type));
        }

        yield return ("unsupported generated column", Table(
            """{ "id": { "type": "integer", "primaryKey": true }, "c": { "type": "integer", "generated": { "expression": "id + 1" } } }"""));

        yield return ("unsupported check constraint", Table(
            """{ "id": { "type": "integer", "primaryKey": true } }""",
            """{ "checks": [{ "name": "chk", "expression": "id > 0" }] }"""));

        yield return ("unsupported sequence", """{ "$schema": "./chetah.schema.json", "sequences": { "s": {} } }""");
        yield return ("unsupported view", """{ "$schema": "./chetah.schema.json", "views": { "v": { "query": "SELECT 1" } } }""");
        yield return ("unsupported materialized view", """{ "$schema": "./chetah.schema.json", "materializedViews": { "m": { "query": "SELECT 1" } } }""");

        yield return ("unsupported table namespace", Table(
            """{ "id": { "type": "integer", "primaryKey": true } }""",
            schema: "other"));

        yield return ("unsupported enum namespace", """
            { "$schema": "./chetah.schema.json",
              "enums": { "kind": { "values": ["a"], "schema": "other" } },
              "tables": { "t": { "columns": { "k": { "type": "kind" } } } } }
            """);

        yield return ("unsupported identity always", Table(
            """{ "id": { "type": "integer", "primaryKey": true, "identity": { "generation": "ALWAYS" } } }"""));
        yield return ("unsupported identity start", Table(
            """{ "id": { "type": "integer", "primaryKey": true, "identity": { "generation": "BY DEFAULT", "start": 10 } } }"""));
        yield return ("unsupported identity increment", Table(
            """{ "id": { "type": "integer", "primaryKey": true, "identity": { "increment": 5 } } }"""));

        foreach (var foreignKey in new[]
        {
            """{ "columns": ["parent_id"], "references": { "table": "parent", "columns": ["id"] }, "deferrable": true }""",
            """{ "columns": ["parent_id"], "references": { "table": "parent", "columns": ["id"] }, "match": "FULL" }""",
            """{ "columns": ["parent_id"], "references": { "table": "parent", "columns": ["id"] }, "match": "PARTIAL" }""",
            """{ "columns": ["parent_id"], "references": { "table": "parent", "columns": ["id"] }, "deferrable": true, "initiallyDeferred": true }""",
            """{ "columns": ["parent_id"], "references": { "table": "other.parent", "columns": ["id"] } }""",
        })
        {
            yield return ("unsupported foreign key", ForeignKeyDocument(foreignKey));
        }

        yield return ("unsupported unique nulls not distinct", Table(
            """{ "id": { "type": "integer", "primaryKey": true }, "c": { "type": "text" } }""",
            """{ "unique": [{ "columns": ["c"], "nullsNotDistinct": true }] }"""));

        foreach (var index in new[]
        {
            """{ "name": "i", "keys": [{ "expression": "lower(c)" }] }""",
            """{ "name": "i", "keys": [{ "column": "c" }], "where": "c IS NOT NULL" }""",
            """{ "name": "i", "keys": [{ "column": "c" }], "include": ["id"] }""",
            """{ "name": "i", "keys": [{ "column": "c", "direction": "desc" }] }""",
            """{ "name": "i", "keys": [{ "column": "c", "nulls": "first" }] }""",
            """{ "name": "i", "keys": [{ "column": "c", "opclass": "text_pattern_ops" }] }""",
            """{ "name": "i", "keys": [{ "column": "c" }], "method": "gin" }""",
            """{ "name": "i", "keys": [{ "column": "c" }], "nullsNotDistinct": true }""",
        })
        {
            yield return ($"unsupported index {index}", Table(
                """{ "id": { "type": "integer", "primaryKey": true }, "c": { "type": "text" } }""",
                $$"""{ "indexes": [{{index}}] }"""));
        }

        foreach (var name in new[] { "sqlite_x", "SQLITE_X", "__chetah_x", "__CHETAH_X" })
        {
            yield return ($"unsupported internal name {name}", $$"""
                { "$schema": "./chetah.schema.json", "tables": { "{{name}}": { "columns": { "id": { "type": "integer" } } } } }
                """);
        }
    }

    /// <summary>A foreign key needs a declared target, so both tables are present.</summary>
    private static string ForeignKeyDocument(string foreignKey) => $$"""
        { "$schema": "./chetah.schema.json", "tables": {
          "parent": { "columns": { "id": { "type": "integer", "primaryKey": true } } },
          "t": {
            "foreignKeys": [{{foreignKey}}],
            "columns": { "id": { "type": "integer", "primaryKey": true }, "parent_id": { "type": "integer" } } } } }
        """;

    private static string TypeDocument(string type) => $$"""
        { "$schema": "./chetah.schema.json", "tables": { "t": { "columns": { "c": { "type": "{{type}}" } } } } }
        """;

    /// <param name="columns">The column object, braces included.</param>
    /// <param name="extra">Additional table properties as an object; its braces are removed so the
    /// properties sit beside <c>schema</c> and <c>columns</c>.</param>
    private static string Table(string columns, string? extra = null, string? schema = null)
    {
        var properties = new List<string>();
        if (schema is not null)
            properties.Add($"\"schema\": \"{schema}\"");
        if (extra is not null)
            properties.Add(extra.Trim()[1..^1].Trim());

        var head = properties.Count == 0 ? "" : string.Join(" ", properties) + ",";
        return $$"""
            { "$schema": "./chetah.schema.json", "tables": { "t": { {{head}}
              "columns": {{columns}} } } }
            """;
    }

    private static bool ToolAccepts(string document, out string why)
    {
        var parsed = SchemaParser.Parse(document);
        if (parsed.Error is not null)
        {
            why = parsed.Error;
            return false;
        }

        var problems = SqliteMigrationDialect.Instance.Unsupported(parsed.Schema!);
        why = string.Join("; ", problems);
        return problems.Count == 0;
    }

    private static (bool Valid, string Details) Evaluate(JsonSchema schema, string document)
    {
        var result = schema.Evaluate(JsonNode.Parse(document), new EvaluationOptions { OutputFormat = OutputFormat.List });
        var details = result.Details?
            .Where(detail => !detail.IsValid)
            .Select(detail => $"{detail.InstanceLocation}: {detail.EvaluationPath}")
            .Take(4)
            ?? Enumerable.Empty<string>();
        return (result.IsValid, string.Join(" | ", details));
    }

    private static JsonSchema Load(string name) =>
        JsonSchema.FromText(File.ReadAllText(Path.Combine(RepositoryRoot(), "schemas", name)));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Chetah.slnx")))
            directory = directory.Parent;

        return directory?.FullName
            ?? throw new InvalidOperationException("Could not find the repository root from " + AppContext.BaseDirectory);
    }
}

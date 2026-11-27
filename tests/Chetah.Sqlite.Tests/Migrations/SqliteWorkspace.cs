using Chetah.CodeGen;
using Chetah.Db;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;

namespace Chetah.Sqlite.Tests.Migrations;

internal sealed record RunResult(int Exit, string Output, MigrationReport Report);

/// <summary>A throwaway checkout (schema file + migrations directory) next to a SQLite file, driven
/// through the real <see cref="MigrationRunner"/>.</summary>
internal sealed class SqliteWorkspace : IDisposable
{
    public SqliteWorkspace()
    {
        Directory = System.IO.Directory.CreateTempSubdirectory("chetah-sqlite-").FullName;
        ConnectionString = $"Data Source={DbPath}";
    }

    public string Directory { get; }

    public string DbPath => Path.Combine(Directory, "app.db");

    public string SchemaPath => Path.Combine(Directory, "chetah-schema.json");

    public string MigrationsDirectory => Path.Combine(Directory, "migrations");

    /// <summary>The SQLite file next to the checkout, unless a test points the workspace somewhere else.</summary>
    public string ConnectionString { get; set; } = "";

    public void Schema(string json) => File.WriteAllText(SchemaPath, json);

    /// <summary>Edits the schema file as JSON, so the <c>"$id"</c> members the tool wrote survive.</summary>
    public void Edit(Action<JsonNode> change)
    {
        var root = JsonNode.Parse(File.ReadAllText(SchemaPath))!;
        change(root);
        File.WriteAllText(SchemaPath, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public static JsonObject Tables(JsonNode root) => root["tables"]!.AsObject();

    public static JsonObject Columns(JsonNode root, string table) => root["tables"]![table]!["columns"]!.AsObject();

    public static JsonNode Column(JsonNode root, string table, string column) => Columns(root, table)[column]!;

    /// <summary>Renames a member, keeping its value (and its <c>"$id"</c>).</summary>
    public static void Rename(JsonObject parent, string from, string to)
    {
        var value = parent[from]!.DeepClone();
        parent.Remove(from);
        parent[to] = value;
    }

    public Task<RunResult> ApplyAsync(bool destructive = false, bool retryFailed = false, SqliteMigrationProvider? provider = null) =>
        RunAsync(runner => runner.ApplyAsync, destructive, retryFailed, false, provider);

    public Task<RunResult> DiffAsync(bool check = false) =>
        RunAsync(runner => runner.DiffAsync, false, false, check, null);

    private async Task<RunResult> RunAsync(
        Func<MigrationRunner, Func<Schema, CancellationToken, Task<int>>> command,
        bool destructive,
        bool retryFailed,
        bool check,
        SqliteMigrationProvider? provider)
    {
        var parsed = SchemaParser.Parse(File.ReadAllText(SchemaPath));
        Assert.Null(parsed.Error);

        var output = new StringWriter();
        var report = new MigrationReport();
        var runner = new MigrationRunner(
            provider ?? new SqliteMigrationProvider(ConnectionString),
            SchemaPath,
            MigrationsDirectory,
            output,
            _ => destructive,
            null,
            check,
            (_, _) => retryFailed ? PendingMigrationAction.Retry : null,
            _ => true,
            report);

        var exit = await command(runner)(parsed.Schema!, CancellationToken.None);
        return new RunResult(exit, output.ToString(), report);
    }

    /// <summary>A plain connection with foreign keys enforced, as an application would open it.</summary>
    public SqliteConnection Open()
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder(ConnectionString) { ForeignKeys = true, Pooling = false }.ConnectionString);
        connection.Open();
        return connection;
    }

    public void Exec(params string[] statements)
    {
        using var connection = Open();
        foreach (var statement in statements)
        {
            using var command = connection.CreateCommand();
            command.CommandText = statement;
            command.ExecuteNonQuery();
        }
    }

    public T? Scalar<T>(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = command.ExecuteScalar();
        return value is null or DBNull ? default : (T)Convert.ChangeType(value, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T));
    }

    public List<string> Query(string sql)
    {
        using var connection = Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        using var reader = command.ExecuteReader();
        var values = new List<string>();
        while (reader.Read())
            values.Add(reader.IsDBNull(0) ? "NULL" : Convert.ToString(reader.GetValue(0), System.Globalization.CultureInfo.InvariantCulture)!);
        return values;
    }

    public string TableSql(string table) =>
        Scalar<string>($"SELECT sql FROM sqlite_schema WHERE type = 'table' AND name = '{table}'") ?? "";

    public string[] Tables() =>
        Query("SELECT name FROM sqlite_schema WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name NOT LIKE '\\_\\_chetah\\_%' ESCAPE '\\' ORDER BY name").ToArray();

    /// <summary>The SQL of the latest journal entry.</summary>
    public string MigrationSql()
    {
        var journal = JsonNode.Parse(File.ReadAllText(Path.Combine(MigrationsDirectory, "_journal.json")))!;
        var id = journal["entries"]!.AsArray().Last()!["id"]!.GetValue<string>();
        return File.ReadAllText(Path.Combine(MigrationsDirectory, id, id + ".sql"));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        System.IO.Directory.Delete(Directory, recursive: true);
    }
}

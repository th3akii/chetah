using Chetah.Tests.Generated;
using Chetah.Sqlite;
using Microsoft.Data.Sqlite;

namespace Chetah.Sqlite.Tests.Runtime;

public enum DbKind
{
    /// <summary>A new file under the temp directory, schema created by raw DDL.</summary>
    TempFile,

    /// <summary>A named shared in-memory database kept alive by the provider.</summary>
    SharedMemory,

    /// <summary>A database file built and filled with raw SQL before Chetah ever opens it.</summary>
    ExistingFile,
}

public sealed record Measurement(int Id, decimal Price, DateTime Taken, string? Note);

/// <summary>A SQLite database whose schema follows the storage conventions, created with raw DDL.</summary>
public sealed class TestDatabase : IAsyncDisposable
{
    public const string Schema = """
        CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT NOT NULL, age INTEGER);
        CREATE TABLE orders (
            id INTEGER PRIMARY KEY,
            user_id INTEGER NOT NULL REFERENCES users (id),
            amount INTEGER NOT NULL,
            note TEXT);
        CREATE TABLE test_widgets (
            id INTEGER PRIMARY KEY,
            label TEXT,
            quantity INTEGER NOT NULL,
            active BOOLEAN_INT NOT NULL,
            token UUID_TEXT,
            created timestamp NOT NULL);
        CREATE TABLE students (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            first_name TEXT NOT NULL,
            age INTEGER,
            nickname TEXT DEFAULT 'none',
            status TEXT NOT NULL DEFAULT 'new',
            display TEXT GENERATED ALWAYS AS (first_name || ' (' || status || ')') VIRTUAL);
        CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT);
        CREATE TABLE always_notes (id INTEGER PRIMARY KEY AUTOINCREMENT, body TEXT);
        CREATE TABLE measurements (
            id INTEGER PRIMARY KEY,
            price NUMERIC_TEXT(30,2) NOT NULL,
            taken timestamptz NOT NULL,
            note TEXT);
        """;

    private const string Seed = """
        INSERT INTO users (id, name, age) VALUES (1, 'Ada', 36), (2, 'Grace', 45), (3, 'Linus', NULL), (4, 'Ada', 17);
        INSERT INTO orders (id, user_id, amount, note) VALUES
            (10, 1, 10, 'alpha'), (11, 1, 20, NULL), (12, 2, 5, 'b%_'), (13, 2, 15, 'Alpha');
        """;

    private static readonly Table MeasurementsTable = new("measurements", new Column[]
    {
        new Column<int>("id") { IsNullable = false },
        new Column<decimal>("price") { IsNullable = false, StoreType = "numeric(30,2)" },
        new Column<DateTime>("taken") { IsNullable = false, StoreType = "timestamptz" },
        new Column<string?>("note"),
    });

    public static readonly IReadOnlyDictionary<Type, ITableBinding> Bindings =
        new Dictionary<Type, ITableBinding>(ChetahSchema.Bindings)
        {
            [typeof(Measurement)] = new TableBinding<Measurement>(
                MeasurementsTable,
                reader => new Measurement(
                    reader.GetInt32(reader.GetOrdinal("id")),
                    reader.GetDecimal(reader.GetOrdinal("price")),
                    reader.GetDateTime(reader.GetOrdinal("taken")),
                    reader.IsDBNull(reader.GetOrdinal("note")) ? null : reader.GetString(reader.GetOrdinal("note"))),
                (reader, offset) => new Measurement(
                    reader.GetInt32(offset),
                    reader.GetDecimal(offset + 1),
                    reader.GetDateTime(offset + 2),
                    reader.IsDBNull(offset + 3) ? null : reader.GetString(offset + 3)),
                new Dictionary<string, string> { ["Id"] = "id", ["Price"] = "price", ["Taken"] = "taken", ["Note"] = "note" }),
        };

    private readonly string? _directory;

    private TestDatabase(string connectionString, string? directory, SqliteDb db)
    {
        ConnectionString = connectionString;
        _directory = directory;
        Db = db;
    }

    public string ConnectionString { get; }

    public SqliteDb Db { get; }

    public static async Task<TestDatabase> CreateAsync(DbKind kind, bool seed = true)
    {
        string? directory = null;
        string connectionString;
        if (kind == DbKind.SharedMemory)
            connectionString = $"Data Source=chetah_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        else
        {
            directory = Directory.CreateTempSubdirectory("chetah-sqlite-").FullName;
            connectionString = $"Data Source={Path.Combine(directory, "test.db")}";
        }

        // The existing-file variant is complete before Chetah opens it; the others are created next to a live SqliteDb.
        var db = new SqliteDb(connectionString, kind == DbKind.ExistingFile ? null : Bindings);
        var database = new TestDatabase(connectionString, directory, db);
        await database.ExecuteAsync(Schema);
        if (seed)
            await database.ExecuteAsync(Seed);

        if (kind == DbKind.ExistingFile)
        {
            await db.DisposeAsync();
            database = new TestDatabase(connectionString, directory, new SqliteDb(connectionString, Bindings));
        }

        return database;
    }

    /// <summary>Raw SQL on its own connection, with foreign keys on like every Chetah connection.</summary>
    public async Task ExecuteAsync(string sql)
    {
        await using var connection = new SqliteConnection(ConnectionString + ";Foreign Keys=True;Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync();
    }

    public async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new SqliteConnection(ConnectionString + ";Pooling=False");
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        var value = await command.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    public async ValueTask DisposeAsync()
    {
        await Db.DisposeAsync();
        if (_directory is not null)
            Directory.Delete(_directory, recursive: true);
    }
}

using System.Data;
using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Chetah.Db;

/// <summary>SQLite implementation of the migration contract.
/// <list type="bullet">
/// <item><b>Lock:</b> <c>BEGIN IMMEDIATE</c> takes SQLite's write lock for the whole run, so a second migrator
/// waits (the connection's busy timeout, 30 s by default) and then fails. Reads are not blocked.</item>
/// <item><b>Transactions:</b> the lock transaction is the outer one and every migration is a <c>SAVEPOINT</c>
/// inside it: a failure rolls back to the savepoint, leaving the earlier migrations of the run intact, and a
/// crash rolls the whole run back. DDL is transactional in SQLite.</item>
/// <item><b>Foreign keys</b> are off for the run (a rebuild's <c>DROP TABLE</c> would otherwise cascade into
/// child rows, and the pragma cannot change inside a transaction) and verified with
/// <c>PRAGMA foreign_key_check</c> before each migration is released; a violation rolls that migration back.</item>
/// </list></summary>
internal sealed class SqliteMigrationProvider : IMigrationProvider, IMigrationErrorClassifier
{
    private const string Savepoint = "chetah_migration";

    private const string CreateStateTable = $"""
        CREATE TABLE IF NOT EXISTS "{SqliteCatalog.MigrationsTable}" (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            hash TEXT NOT NULL,
            name TEXT NOT NULL,
            applied_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP
        )
        """;

    /// <summary>Identity registry; see the PostgreSQL provider. <c>table_id</c> is 0 for a table row, so the
    /// scoped key is a plain primary key.</summary>
    private const string CreateObjectsTable = $"""
        CREATE TABLE IF NOT EXISTS "{SqliteCatalog.ObjectsTable}" (
            id INTEGER NOT NULL,
            kind TEXT NOT NULL CHECK (kind IN ('table', 'column')),
            table_id INTEGER NOT NULL DEFAULT 0,
            name TEXT NOT NULL,
            dropped_at TEXT,
            declared_default TEXT,
            applied_default TEXT,
            PRIMARY KEY (kind, table_id, id),
            CHECK ((kind = 'table') = (table_id = 0))
        )
        """;

    private const string CreateObjectsLiveName = $"""
        CREATE UNIQUE INDEX IF NOT EXISTS "{SqliteCatalog.ObjectsTable}_live_name"
            ON "{SqliteCatalog.ObjectsTable}" (kind, table_id, name) WHERE dropped_at IS NULL
        """;

    private readonly string _connectionString;
    private bool _locked;

    /// <param name="connectionString">A Microsoft.Data.Sqlite connection string, or a bare file path. A
    /// malformed one is rejected with <see cref="ArgumentException"/> when the connection opens, like Npgsql's.</param>
    public SqliteMigrationProvider(string connectionString) => _connectionString = connectionString;

    public IMigrationDialect Dialect => SqliteMigrationDialect.Instance;

    public IMigrationErrorClassifier Errors => this;

    public bool IsDatabaseError(Exception exception) => exception is SqliteException;

    public bool IsInvalidConnectionString(Exception exception) => exception is ArgumentException;

    public async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var builder = new SqliteConnectionStringBuilder(
            _connectionString.Contains('=') ? _connectionString : $"Data Source={_connectionString}")
        {
            ForeignKeys = true,
            // The run owns its connection; a pooled one would keep its lock transaction and pragmas alive.
            Pooling = false,
        };
        var connection = new SqliteConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public async Task AcquireLockAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, null, "PRAGMA foreign_keys = OFF", cancellationToken);
        try
        {
            await ExecuteAsync(connection, null, "BEGIN IMMEDIATE", cancellationToken);
            _locked = true;
        }
        catch (SqliteException exception) when (exception.SqliteErrorCode is 5 or 6)
        {
            throw new InvalidOperationException(
                "Another migration run holds the migration lock on this database. Nothing was executed; retry when it finishes.",
                exception);
        }
    }

    public async Task ReleaseLockAsync(DbConnection connection)
    {
        if (!_locked)
            return;

        _locked = false;
        await ExecuteAsync(connection, null, "COMMIT", CancellationToken.None);
        await ExecuteAsync(connection, null, "PRAGMA foreign_keys = ON", CancellationToken.None);
    }

    public async Task<DbTransaction> BeginTransactionAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, null, $"SAVEPOINT {Savepoint}", cancellationToken);
        return new SavepointTransaction((SqliteConnection)connection);
    }

    /// <summary>Runs one statement. The transaction is not attached to the command: the lock transaction is
    /// raw SQL on the connection, so every command already runs inside it.</summary>
    public async Task ExecuteAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = ((SqliteConnection)connection).CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task EnsureMetadataAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, null, CreateStateTable, cancellationToken);
        await ExecuteAsync(connection, null, CreateObjectsTable, cancellationToken);
        await ExecuteAsync(connection, null, CreateObjectsLiveName, cancellationToken);
    }

    public async Task<CatalogState> ReadCatalogAsync(DbConnection connection, CancellationToken cancellationToken) =>
        await SqliteCatalog.ReadAsync((SqliteConnection)connection, cancellationToken);

    public async Task<IReadOnlyDictionary<(string Table, string Column), string?>> ReadDefaultsAsync(
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken) =>
        CatalogDefaults.Of(await ReadCatalogAsync(connection, cancellationToken));

    /// <summary>What this database has applied, as id → hash. A missing table is an empty history: a
    /// read-only inspection must not create it.</summary>
    public async Task<Dictionary<string, string>> ReadAppliedAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var applied = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!await TableExistsAsync(connection, SqliteCatalog.MigrationsTable, cancellationToken))
            return applied;

        foreach (var (name, hash) in await SqliteCatalog.QueryAsync(
            (SqliteConnection)connection,
            $"SELECT name, hash FROM \"{SqliteCatalog.MigrationsTable}\"",
            [],
            row => (row.GetString(0), row.GetString(1)),
            cancellationToken))
            applied[name] = hash;
        return applied;
    }

    internal static async Task<bool> TableExistsAsync(DbConnection connection, string table, CancellationToken cancellationToken) =>
        (await SqliteCatalog.QueryAsync(
            (SqliteConnection)connection,
            "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = $name",
            [("$name", table)],
            row => row.GetInt64(0),
            cancellationToken)).Count > 0;

    public async Task RecordAppliedAsync(
        DbConnection connection,
        DbTransaction? transaction,
        JournalEntry entry,
        CancellationToken cancellationToken)
    {
        await using var command = ((SqliteConnection)connection).CreateCommand();
        command.CommandText = $"INSERT INTO \"{SqliteCatalog.MigrationsTable}\" (hash, name) VALUES ($hash, $name)";
        command.Parameters.AddWithValue("$hash", entry.Hash);
        command.Parameters.AddWithValue("$name", entry.Id);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IdentityRegistry> ReadIdentitiesAsync(
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken) =>
        await SqliteIdentityRegistry.ReadAsync((SqliteConnection)connection, cancellationToken);

    public async Task SynchronizeIdentitiesAsync(
        DbConnection connection,
        DbTransaction transaction,
        CatalogState desired,
        SchemaIds ids,
        IReadOnlyDictionary<(string Table, string Column), string?> applied,
        IdentityRegistry registry,
        CancellationToken cancellationToken,
        bool recordDeclarations = true) =>
        await SqliteIdentityRegistry.SynchronizeAsync(
            (SqliteConnection)connection,
            desired,
            ids,
            applied,
            registry,
            cancellationToken,
            recordDeclarations);

    public async Task<bool> HasNullsAsync(DbConnection connection, string table, string column, CancellationToken cancellationToken) =>
        await ExistsAsync(connection, $"SELECT EXISTS (SELECT 1 FROM {Quote(table)} WHERE {Quote(column)} IS NULL)", cancellationToken);

    public async Task<bool> HasRowsAsync(DbConnection connection, string table, CancellationToken cancellationToken) =>
        await ExistsAsync(connection, $"SELECT EXISTS (SELECT 1 FROM {Quote(table)})", cancellationToken);

    private static string Quote(string identifier) => SqliteMigrationDialect.Instance.Quote(identifier);

    private static async Task<bool> ExistsAsync(DbConnection connection, string sql, CancellationToken cancellationToken) =>
        (await SqliteCatalog.QueryAsync((SqliteConnection)connection, sql, [], row => row.GetInt64(0), cancellationToken))[0] != 0;

    /// <summary>One migration inside the run's lock transaction. Commit verifies foreign keys first, so a
    /// rebuild that orphaned rows is a failed migration rather than a silently corrupt database.</summary>
    private sealed class SavepointTransaction(SqliteConnection connection) : DbTransaction
    {
        private bool _finished;

        protected override DbConnection? DbConnection => connection;

        public override IsolationLevel IsolationLevel => IsolationLevel.Serializable;

        public override void Commit() => CommitAsync().GetAwaiter().GetResult();

        public override void Rollback() => RollbackAsync().GetAwaiter().GetResult();

        public override async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            var violations = await SqliteCatalog.QueryAsync(
                connection,
                "SELECT \"table\", rowid, parent FROM pragma_foreign_key_check LIMIT 5",
                [],
                row => $"{row.GetString(0)} row {(row.IsDBNull(1) ? "?" : row.GetInt64(1))} references a missing row in {row.GetString(2)}",
                cancellationToken);
            if (violations.Count > 0)
                throw new SqliteException("foreign key check failed: " + string.Join("; ", violations), 19);

            await FinishAsync($"RELEASE {Savepoint}", cancellationToken);
        }

        public override async Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            if (_finished)
                return;

            await ExecuteRawAsync($"ROLLBACK TO {Savepoint}", cancellationToken);
            await FinishAsync($"RELEASE {Savepoint}", cancellationToken);
        }

        public override async ValueTask DisposeAsync()
        {
            await RollbackAsync();
            await base.DisposeAsync();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                RollbackAsync().GetAwaiter().GetResult();
            base.Dispose(disposing);
        }

        private async Task FinishAsync(string sql, CancellationToken cancellationToken)
        {
            _finished = true;
            await ExecuteRawAsync(sql, cancellationToken);
            // A rebuild that failed halfway leaves the pragma on; it is not transactional.
            await ExecuteRawAsync("PRAGMA legacy_alter_table = OFF", cancellationToken);
        }

        private async Task ExecuteRawAsync(string sql, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}

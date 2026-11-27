using System.Data.Common;
using Chetah.CodeGen;
using Npgsql;

namespace Chetah.Db;

/// <summary>PostgreSQL implementation of the migration contract: catalog introspection, fixed
/// <c>chetah</c> schema for metadata, session advisory lock and Npgsql error mapping. Behavior and
/// emitted SQL are unchanged from when the migration engine owned them directly.</summary>
internal sealed class PostgresMigrationProvider : IMigrationProvider, IMigrationErrorClassifier
{
    private const string CreateStateTable = """
        CREATE TABLE IF NOT EXISTS "chetah"."migrations" (
            id bigserial NOT NULL,
            hash text NOT NULL,
            name text NOT NULL,
            applied_at timestamptz NOT NULL DEFAULT now()
        )
        """;

    /// <summary>Identity registry: one row per object Chetah ever declared, with dropped rows kept as
    /// tombstones. Stored instead of a counter so an id cannot be reissued twice, and one live row per
    /// <c>(kind, parent, name)</c> so a name cannot be tracked by two identities.</summary>
    private const string CreateObjectsTable = """
        CREATE TABLE IF NOT EXISTS "chetah"."objects" (
            id bigint NOT NULL,
            kind text NOT NULL,
            table_id bigint,
            name text NOT NULL,
            dropped_at timestamptz,
            CONSTRAINT objects_kind_check CHECK (kind IN ('table', 'column')),
            CONSTRAINT objects_parent_check CHECK ((kind = 'table') = (table_id IS NULL))
        );

        -- Column ids are scoped to their table, so the identity key is (kind, parent, id): the same
        -- number may name a column in two different tables. Registries written before that change
        -- carried a global primary key on id, which is dropped here.
        ALTER TABLE "chetah"."objects" DROP CONSTRAINT IF EXISTS "objects_pkey";

        CREATE UNIQUE INDEX IF NOT EXISTS "objects_scoped_id"
            ON "chetah"."objects" (kind, coalesce(table_id, 0), id);

        CREATE UNIQUE INDEX IF NOT EXISTS "objects_live_name"
            ON "chetah"."objects" (kind, coalesce(table_id, 0), name)
            WHERE dropped_at IS NULL;

        ALTER TABLE "chetah"."objects" ADD COLUMN IF NOT EXISTS declared_default text;
        ALTER TABLE "chetah"."objects" ADD COLUMN IF NOT EXISTS applied_default text;
        """;

    /// <summary>Session-level advisory lock key. Every command takes it, so two runs against one
    /// database cannot both plan from the same state, both allocate the same identity, or both write
    /// the same migration. Released when the run ends; a crashed run releases it with its session.</summary>
    private const long MigrationLockKey = 0x6368_6574_6168;

    private const int LockTimeoutMs = 30_000;

    private readonly string _connectionString;
    private string _schema = "";

    public PostgresMigrationProvider(string connectionString) => _connectionString = connectionString;

    public IMigrationDialect Dialect => PostgresMigrationDialect.Instance;

    public IMigrationErrorClassifier Errors => this;

    public bool IsDatabaseError(Exception exception) => exception is NpgsqlException;

    /// <summary>Npgsql rejects a malformed connection string with ArgumentException before connecting.</summary>
    public bool IsInvalidConnectionString(Exception exception) => exception is ArgumentException;

    public async Task<DbConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync(cancellationToken);

        // Skip Chetah's own schema: it may be on the search path (a role named `chetah` puts it
        // first), and application objects never live there.
        await using var command = new NpgsqlCommand(
            $"""
            SELECT s
            FROM unnest(current_schemas(false)) WITH ORDINALITY AS t(s, i)
            WHERE s <> 'chetah'
            ORDER BY i
            LIMIT 1
            """,
            connection);
        var schema = await command.ExecuteScalarAsync(cancellationToken);
        if (schema is null or DBNull)
        {
            await connection.DisposeAsync();
            throw new InvalidOperationException(
                "The connection's search path resolves to no application schema. "
                + "Point it at a schema that exists; Chetah's own \"chetah\" schema is not a candidate.");
        }

        _schema = (string)schema;

        // Recorded SQL uses unqualified object names, so the connection must resolve exactly one
        // application schema: the one the plan was computed against. Without this, a role-named
        // schema on the search path could capture objects Chetah creates.
        await using (var pin = new NpgsqlCommand(
            $"SET search_path TO {PostgresMigrationDialect.QuoteIdentifier(_schema)}",
            connection))
            await pin.ExecuteNonQueryAsync(cancellationToken);

        return connection;
    }

    public async Task AcquireLockAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        for (var waited = 0; waited <= LockTimeoutMs; waited += 200)
        {
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock($1)", (NpgsqlConnection)connection);
            command.Parameters.Add(new NpgsqlParameter { Value = MigrationLockKey });
            if ((bool)(await command.ExecuteScalarAsync(cancellationToken))!)
                return;

            await Task.Delay(200, cancellationToken);
        }

        throw new InvalidOperationException(
            "Another migration run holds the migration lock on this database. Nothing was executed; retry when it finishes.");
    }

    public async Task ReleaseLockAsync(DbConnection connection)
    {
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock($1)", (NpgsqlConnection)connection);
            command.Parameters.Add(new NpgsqlParameter { Value = MigrationLockKey });
            await command.ExecuteScalarAsync();
        }
        catch (NpgsqlException)
        {
            // The session ended, which released the lock anyway.
        }
    }

    public async Task<DbTransaction> BeginTransactionAsync(DbConnection connection, CancellationToken cancellationToken) =>
        await connection.BeginTransactionAsync(cancellationToken);

    public async Task ExecuteAsync(
        DbConnection connection,
        DbTransaction? transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)connection, (NpgsqlTransaction?)transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Creates the internal schema and moves an applied-state table from before the move
    /// into it, so an existing database keeps its migration history and ids.
    /// <para>One transaction: a run interrupted between SET SCHEMA and RENAME would leave the history
    /// stranded as <c>"chetah"."chetah_migrations"</c>, the next run would see no state table and
    /// create an empty one, and every journal entry would look unapplied.</para></summary>
    public async Task EnsureMetadataAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var npgsql = (NpgsqlConnection)connection;
        await using var transaction = await npgsql.BeginTransactionAsync(cancellationToken);

        await ExecuteAsync(
            npgsql,
            transaction,
            $"CREATE SCHEMA IF NOT EXISTS {PostgresCatalog.InternalSchema}",
            cancellationToken);

        await ExecuteAsync(npgsql, transaction, CreateObjectsTable, cancellationToken);

        var renamed = await RelationExistsAsync(
            npgsql, transaction, PostgresCatalog.InternalSchemaName, "migrations", cancellationToken);
        var stranded = await RelationExistsAsync(
            npgsql, transaction, PostgresCatalog.InternalSchemaName, PostgresCatalog.LegacyStateTable, cancellationToken);
        var legacy = await RelationExistsAsync(
            npgsql, transaction, _schema, PostgresCatalog.LegacyStateTable, cancellationToken);

        if (!renamed && stranded && legacy)
            throw new InvalidOperationException(
                $"Both \"{_schema}\".\"{PostgresCatalog.LegacyStateTable}\" and "
                + $"\"{PostgresCatalog.InternalSchemaName}\".\"{PostgresCatalog.LegacyStateTable}\" exist. "
                + "Merge them by hand before rerunning; Chetah will not guess which history is authoritative.");

        if (!renamed && (stranded || legacy))
        {
            if (!stranded)
                await ExecuteAsync(
                    npgsql,
                    transaction,
                    $"ALTER TABLE {PostgresCatalog.Qualified(_schema, PostgresCatalog.LegacyStateTable)} SET SCHEMA {PostgresCatalog.InternalSchema}",
                    cancellationToken);

            await ExecuteAsync(
                npgsql,
                transaction,
                $"ALTER TABLE {PostgresCatalog.Qualified(PostgresCatalog.InternalSchemaName, PostgresCatalog.LegacyStateTable)} RENAME TO \"migrations\"",
                cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);

        await ExecuteAsync(npgsql, null, CreateStateTable, cancellationToken);
    }

    private static async Task<bool> RelationExistsAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction? transaction,
        string schema,
        string relation,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT EXISTS (
                SELECT 1 FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname = $1 AND c.relname = $2 AND c.relkind = 'r')
            """,
            connection,
            transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = schema });
        command.Parameters.Add(new NpgsqlParameter { Value = relation });
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<CatalogState> ReadCatalogAsync(DbConnection connection, CancellationToken cancellationToken) =>
        await PostgresCatalog.ReadAsync((NpgsqlConnection)connection, _schema, cancellationToken);

    public async Task<IReadOnlyDictionary<(string Table, string Column), string?>> ReadDefaultsAsync(
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken) =>
        await PostgresCatalog.ReadDefaultsAsync(
            (NpgsqlConnection)connection,
            _schema,
            (NpgsqlTransaction?)transaction,
            cancellationToken);

    /// <summary>What this database has applied, as id → hash. A missing table is an empty history:
    /// a read-only inspection must not create it.</summary>
    public async Task<Dictionary<string, string>> ReadAppliedAsync(
        DbConnection connection,
        CancellationToken cancellationToken)
    {
        var npgsql = (NpgsqlConnection)connection;
        await using (var exists = new NpgsqlCommand(
            """SELECT to_regclass('"chetah"."migrations"') IS NOT NULL""",
            npgsql))
        {
            if (!(bool)(await exists.ExecuteScalarAsync(cancellationToken))!)
                return new Dictionary<string, string>(StringComparer.Ordinal);
        }

        await using var command = new NpgsqlCommand(
            $"SELECT name, hash FROM {PostgresCatalog.StateTable}",
            npgsql);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        var applied = new Dictionary<string, string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
            applied[reader.GetString(0)] = reader.GetString(1);
        return applied;
    }

    public async Task RecordAppliedAsync(
        DbConnection connection,
        DbTransaction? transaction,
        JournalEntry entry,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"INSERT INTO {PostgresCatalog.StateTable} (hash, name) VALUES ($1, $2)",
            (NpgsqlConnection)connection,
            (NpgsqlTransaction?)transaction);
        command.Parameters.Add(new NpgsqlParameter { Value = entry.Hash });
        command.Parameters.Add(new NpgsqlParameter { Value = entry.Id });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<IdentityRegistry> ReadIdentitiesAsync(
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken) =>
        await PostgresIdentityRegistry.ReadAsync(
            (NpgsqlConnection)connection,
            (NpgsqlTransaction?)transaction,
            cancellationToken);

    public async Task SynchronizeIdentitiesAsync(
        DbConnection connection,
        DbTransaction transaction,
        CatalogState desired,
        SchemaIds ids,
        IReadOnlyDictionary<(string Table, string Column), string?> applied,
        IdentityRegistry registry,
        CancellationToken cancellationToken,
        bool recordDeclarations = true) =>
        await PostgresIdentityRegistry.SynchronizeAsync(
            (NpgsqlConnection)connection,
            (NpgsqlTransaction)transaction,
            desired,
            ids,
            applied,
            registry,
            cancellationToken,
            recordDeclarations);

    public async Task<bool> HasNullsAsync(
        DbConnection connection,
        string table,
        string column,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT EXISTS (SELECT 1 FROM {PostgresCatalog.Qualified(_schema, table)} WHERE {PostgresMigrationDialect.QuoteIdentifier(column)} IS NULL)",
            (NpgsqlConnection)connection);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    public async Task<bool> HasRowsAsync(DbConnection connection, string table, CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"SELECT EXISTS (SELECT 1 FROM {PostgresCatalog.Qualified(_schema, table)})",
            (NpgsqlConnection)connection);
        return (bool)(await command.ExecuteScalarAsync(cancellationToken))!;
    }
}

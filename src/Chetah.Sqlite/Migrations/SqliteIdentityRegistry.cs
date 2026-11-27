using Microsoft.Data.Sqlite;

namespace Chetah.Db;

/// <summary>Reads and writes the identity registry in <c>__chetah_objects</c>. The rows themselves
/// (<see cref="IdentityRegistry"/>) and matching them to the schema are provider-neutral; only the
/// storage is SQLite's. A table row has <c>table_id = 0</c>.</summary>
internal static class SqliteIdentityRegistry
{
    private const string Table = "\"" + SqliteCatalog.ObjectsTable + "\"";

    /// <summary>Reads the registry, or an empty one when the database has never been initialised: a
    /// read-only inspection of a fresh database must not create anything to do so.</summary>
    public static async Task<IdentityRegistry> ReadAsync(SqliteConnection connection, CancellationToken cancellationToken)
    {
        if (!await SqliteMigrationProvider.TableExistsAsync(connection, SqliteCatalog.ObjectsTable, cancellationToken))
            return IdentityRegistry.Empty;

        return new IdentityRegistry(await SqliteCatalog.QueryAsync(
            connection,
            $"SELECT id, kind, table_id, name, dropped_at IS NOT NULL, declared_default, applied_default FROM {Table} ORDER BY id",
            [],
            row => new IdentityRow(
                row.GetInt64(0),
                row.GetString(1),
                row.GetInt64(2) is var scope and not 0 ? scope : null,
                row.GetString(3),
                row.GetInt64(4) != 0,
                row.IsDBNull(5) ? null : row.GetString(5),
                row.IsDBNull(6) ? null : row.GetString(6)),
            cancellationToken));
    }

    /// <summary>Writes the declared state into the registry after the DDL ran, inside the migration's
    /// savepoint: every declared object that now exists becomes a live row carrying its id (renames
    /// included) and the default pair, and every id the schema no longer declares is kept as a tombstone.
    /// See the PostgreSQL registry for the meaning of <paramref name="applied"/>, <paramref name="registry"/>
    /// and <paramref name="recordDeclarations"/>.</summary>
    public static async Task SynchronizeAsync(
        SqliteConnection connection,
        CatalogState desired,
        SchemaIds ids,
        IReadOnlyDictionary<(string Table, string Column), string?> applied,
        IdentityRegistry registry,
        CancellationToken cancellationToken,
        bool recordDeclarations = true)
    {
        var existing = applied.Keys
            .GroupBy(key => key.Table, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => group.Select(key => key.Column).ToHashSet(StringComparer.Ordinal),
                StringComparer.Ordinal);

        var rows = new List<(string Kind, long Scope, long Id, string Name, string? Declared, string? Applied)>();
        foreach (var table in desired.Tables)
        {
            // A replayed entry only created what it created: recording an object that is not there yet
            // would let the registry claim ids the database has never seen.
            if (!existing.ContainsKey(table.Name))
                continue;

            rows.Add(("table", 0, ids.Tables[table.Name], table.Name, null, null));

            foreach (var column in table.Columns.Where(column => existing[table.Name].Contains(column.Name)))
            {
                var appliedDefault = applied.GetValueOrDefault((table.Name, column.Name));
                // A declaration is recorded as applied only when it is applied: on adoption the database may
                // still be missing it, and recording it would suppress the change.
                var declaredDefault = recordDeclarations || appliedDefault == column.Default
                    ? column.RawDefault ?? column.Default
                    : null;
                rows.Add(("column", ids.Tables[table.Name], ids.Columns[(table.Name, column.Name)], column.Name, declaredDefault, appliedDefault));
            }
        }

        // Kept: declared (a later pending migration may still create it) or physically present (drift).
        var surviving = rows.Select(row => (row.Kind, row.Scope, row.Id)).ToHashSet();
        var tableNames = registry.Rows.Where(row => !row.Dropped && row.Kind == "table").ToDictionary(row => row.Id, row => row.Name);
        foreach (var row in registry.Rows.Where(row => !row.Dropped))
        {
            var present = row.Kind == "table"
                ? existing.ContainsKey(row.Name)
                : row.TableId is { } parent
                    && tableNames.TryGetValue(parent, out var parentName)
                    && existing.TryGetValue(parentName, out var columns)
                    && columns.Contains(row.Name);

            if (present)
                surviving.Add((row.Kind, row.TableId ?? 0, row.Id));
        }

        // Tombstones first: a dropped object must release its live name before a new one takes it.
        foreach (var (kind, scope, id) in await SqliteCatalog.QueryAsync(
            connection,
            $"SELECT kind, table_id, id FROM {Table} WHERE dropped_at IS NULL",
            [],
            row => (row.GetString(0), row.GetInt64(1), row.GetInt64(2)),
            cancellationToken))
        {
            if (surviving.Contains((kind, scope, id)))
                continue;

            await ExecuteAsync(
                connection,
                $"UPDATE {Table} SET dropped_at = strftime('%Y-%m-%d %H:%M:%f', 'now') WHERE kind = $kind AND table_id = $scope AND id = $id",
                [("$kind", kind), ("$scope", scope), ("$id", id)],
                cancellationToken);
        }

        foreach (var row in rows)
            await ExecuteAsync(
                connection,
                $"""
                INSERT INTO {Table} (id, kind, table_id, name, dropped_at, declared_default, applied_default)
                VALUES ($id, $kind, $scope, $name, NULL, $declared, $applied)
                ON CONFLICT (kind, table_id, id) DO UPDATE SET
                    name = excluded.name,
                    dropped_at = NULL,
                    declared_default = excluded.declared_default,
                    applied_default = excluded.applied_default
                """,
                [("$id", row.Id), ("$kind", row.Kind), ("$scope", row.Scope), ("$name", row.Name), ("$declared", (object?)row.Declared ?? DBNull.Value), ("$applied", (object?)row.Applied ?? DBNull.Value)],
                cancellationToken);
    }

    private static async Task ExecuteAsync(
        SqliteConnection connection,
        string sql,
        IReadOnlyList<(string Name, object Value)> parameters,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}

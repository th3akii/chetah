using Chetah.Schemas;

namespace Chetah.Db;

/// <summary>One row of the identity registry (provider storage lives in the provider): an identity
/// that was handed out and may since have been dropped. Dropped rows stay as tombstones so an id is
/// never reissued to a different object. For a column, the default pair records what the schema file
/// asked for and what the database ended up holding: a provider rewrites some expressions
/// (<c>1 + 1</c> stays, <c>pg_catalog.now()</c> becomes <c>now()</c>), and comparing only text would
/// regenerate the same migration forever.</summary>
internal sealed record IdentityRow(
    long Id,
    string Kind,
    long? TableId,
    string Name,
    bool Dropped,
    string? DeclaredDefault = null,
    string? AppliedDefault = null);

/// <summary>The recorded identities, live and tombstoned. Table ids are unique among tables; column
/// ids are unique within their table, so a column id is only meaningful together with its table.</summary>
internal sealed record IdentityRegistry(IReadOnlyList<IdentityRow> Rows)
{
    public static readonly IdentityRegistry Empty = new([]);

    /// <summary>Highest table id ever handed out, tombstones included.</summary>
    public long MaxTableId => Rows
        .Where(row => row.Kind == "table")
        .Select(row => row.Id)
        .DefaultIfEmpty(0)
        .Max();

    /// <summary>Highest column id handed out inside one table, tombstones included.</summary>
    public long MaxColumnId(long tableId) => Rows
        .Where(row => row.Kind == "column" && row.TableId == tableId)
        .Select(row => row.Id)
        .DefaultIfEmpty(0)
        .Max();

    public IdentityRow? Table(long id) =>
        Rows.FirstOrDefault(row => row.Kind == "table" && row.Id == id);

    public IdentityRow? Column(long tableId, long id) =>
        Rows.FirstOrDefault(row => row.Kind == "column" && row.TableId == tableId && row.Id == id);

    public IReadOnlyList<IdentityRow> Live(string kind) =>
        Rows.Where(row => !row.Dropped && row.Kind == kind).ToArray();
}

/// <summary>A declared table with its identity. <paramref name="LiveName"/> is the name the registry
/// currently records for that id, and differs from <paramref name="Name"/> only for a rename.</summary>
internal sealed record ResolvedTable(string Name, long Id, string? LiveName);

/// <summary>A declared column with its identity; <paramref name="LiveName"/> drives renames, and the
/// recorded default pair tells the diff whether a default really changed.</summary>
internal sealed record ResolvedColumn(
    string Table,
    long TableId,
    string Name,
    long Id,
    string? LiveName,
    string? DeclaredDefault = null,
    string? AppliedDefault = null);

/// <summary>Declared objects matched to their persistent ids, plus anything that must be resolved by
/// hand before a plan can be trusted.</summary>
internal sealed record ResolvedIdentities(
    IReadOnlyDictionary<string, ResolvedTable> Tables,
    IReadOnlyDictionary<(string Table, string Column), ResolvedColumn> Columns,
    IReadOnlyList<string> Refusals)
{
    public bool CanApply => Refusals.Count == 0;
}

/// <summary>Matches the declared schema to recorded identities.
///
/// Names alone cannot decide whether a column was renamed or replaced: both look like "one name
/// gone, one name new". The id in the schema file is the answer — a rename keeps it, a replacement
/// does not — so a lost or duplicated id is reported and refused instead of guessed at, and an
/// intentional replacement has to say so (<c>--drop-add</c>).</summary>
internal static class Identity
{
    /// <param name="dropAdd">Objects the user explicitly declared as new (<c>table</c> or
    /// <c>table.column</c>), resolving "dropped one column, added another" into a DROP plus an ADD
    /// rather than a rename.</param>
    public static ResolvedIdentities Resolve(
        Schema schema,
        SchemaIds ids,
        IdentityRegistry registry,
        IReadOnlySet<string> dropAdd)
    {
        var refusals = new List<string>();
        var tables = new Dictionary<string, ResolvedTable>(StringComparer.Ordinal);
        var columns = new Dictionary<(string Table, string Column), ResolvedColumn>();
        var claimedTables = new Dictionary<long, string>();
        // Column ids are scoped to their table, so the table is part of the key.
        var claimedColumns = new Dictionary<(long TableId, long Id), string>();

        foreach (var table in schema.Tables)
        {
            var id = ids.Tables[table.Name];
            var row = registry.Table(id);

            if (row is { Dropped: true })
            {
                refusals.Add(
                    $"Table '{table.Name}': \"$id\" {id} was removed from this database earlier. Ids are never reused; "
                    + "delete that \"$id\" so a fresh one is allocated.");
                continue;
            }

            if (row is not null
                && row.Name != table.Name
                && registry.Live("table").Any(live => live.Name == table.Name && live.Id != id))
            {
                refusals.Add(
                    $"Table '{table.Name}': \"$id\" {id} currently names table '{row.Name}', and a different table "
                    + $"'{table.Name}' is already tracked. Fix one of the \"$id\" values by hand.");
                continue;
            }

            // An id this database has never seen, for a name it already tracks under another id: the
            // file and the database were adopted separately. Remapping either side silently would
            // turn one of them into a different object. An id another declaration resolves to is not a
            // contradiction: that declaration is the tracked object under its new name.
            if (row is null
                && registry.Live("table").FirstOrDefault(live =>
                    live.Name == table.Name && !ids.Tables.Values.Contains(live.Id)) is { } tracked)
            {
                refusals.Add(
                    $"Table '{table.Name}': the schema file says \"$id\" {id}, but this database tracks that table "
                    + $"as id {tracked.Id}. Delete the \"$id\" so id {tracked.Id} is adopted, or set it to "
                    + $"{tracked.Id}; ids are never remapped silently.");
                continue;
            }

            // Ids are issued by Chetah. A number this database never issued, for a table it does not
            // know, is a hand-written id: it cannot be allowed to collide with one issued later.
            if (row is null && id <= registry.MaxTableId)
            {
                refusals.Add(
                    $"Table '{table.Name}': \"$id\" {id} was never issued by Chetah (this database has issued table "
                    + $"ids up to {registry.MaxTableId}). Ids are assigned by the tool; delete that \"$id\" so a fresh "
                    + "one is allocated.");
                continue;
            }

            // Nothing may be persisted with two declarations claiming one id: the file would stop
            // parsing and the registry write would collide.
            if (claimedTables.TryGetValue(id, out var claimedByTable))
            {
                refusals.Add(
                    $"Table '{table.Name}': \"$id\" {id} is already claimed by table '{claimedByTable}'. "
                    + "Ids identify one table forever; delete the duplicated \"$id\" so a fresh one is allocated.");
                continue;
            }

            claimedTables.Add(id, table.Name);
            tables[table.Name] = new ResolvedTable(table.Name, id, row?.Name);
        }

        foreach (var table in schema.Tables)
        {
            if (!tables.TryGetValue(table.Name, out var resolved))
                continue;

            foreach (var column in table.Columns)
            {
                var id = ids.Columns[(table.Name, column.Name)];
                var row = registry.Column(resolved.Id, id);

                if (row is { Dropped: true })
                {
                    refusals.Add(
                        $"Column '{table.Name}.{column.Name}': \"$id\" {id} was removed from this database earlier. "
                        + "Ids are never reused; delete that \"$id\" so a fresh one is allocated.");
                    continue;
                }

                if (row is not null
                    && row.Name != column.Name
                    && registry.Live("column").Any(live =>
                        live.TableId == resolved.Id && live.Name == column.Name && live.Id != id))
                {
                    refusals.Add(
                        $"Column '{table.Name}.{column.Name}': \"$id\" {id} currently names '{row.Name}', and a "
                        + $"different column '{column.Name}' is already tracked. Fix one of the \"$id\" values by hand.");
                    continue;
                }

                if (row is null
                    && registry.Live("column").FirstOrDefault(live =>
                        live.TableId == resolved.Id
                        && live.Name == column.Name
                        && !ids.Columns.Any(claimed => claimed.Key.Table == table.Name && claimed.Value == live.Id))
                        is { } trackedColumn)
                {
                    refusals.Add(
                        $"Column '{table.Name}.{column.Name}': the schema file says \"$id\" {id}, but this database "
                        + $"tracks that column as id {trackedColumn.Id}. Delete the \"$id\" so id {trackedColumn.Id} is "
                        + "adopted, or set it to " + $"{trackedColumn.Id}; ids are never remapped silently.");
                    continue;
                }

                // Same rule inside a table: an id this database never issued for this table, for a
                // column it does not know, was written by hand rather than allocated.
                var issued = registry.MaxColumnId(resolved.Id);
                if (row is null && id <= issued)
                {
                    refusals.Add(
                        $"Column '{table.Name}.{column.Name}': \"$id\" {id} was never issued by Chetah for table "
                        + $"'{table.Name}' (it has issued up to {issued}). Ids are assigned by the tool; delete that "
                        + "\"$id\" so a fresh one is allocated.");
                    continue;
                }

                if (claimedColumns.TryGetValue((resolved.Id, id), out var claimedByColumn))
                {
                    refusals.Add(
                        $"Column '{table.Name}.{column.Name}': \"$id\" {id} is already claimed by column "
                        + $"'{claimedByColumn}' in table '{table.Name}'. Ids identify one column forever within their "
                        + "table; delete the duplicated \"$id\" so a fresh one is allocated.");
                    continue;
                }

                claimedColumns.Add((resolved.Id, id), $"{table.Name}.{column.Name}");
                columns[(table.Name, column.Name)] = new ResolvedColumn(
                    table.Name,
                    resolved.Id,
                    column.Name,
                    id,
                    row?.Name,
                    row?.DeclaredDefault,
                    row?.AppliedDefault);
            }
        }

        RefuseAmbiguousReplacements(schema, ids, registry, dropAdd, tables, columns, claimedTables, claimedColumns, refusals);

        return new ResolvedIdentities(tables, columns, refusals);
    }

    /// <summary>An object with a brand-new identity alongside a tracked object that vanished is
    /// either a rename whose id got lost or an intentional replacement. Neither is inferred.</summary>
    private static void RefuseAmbiguousReplacements(
        Schema schema,
        SchemaIds ids,
        IdentityRegistry registry,
        IReadOnlySet<string> dropAdd,
        Dictionary<string, ResolvedTable> tables,
        Dictionary<(string Table, string Column), ResolvedColumn> columns,
        IReadOnlyDictionary<long, string> claimedTables,
        IReadOnlyDictionary<(long TableId, long Id), string> claimedColumns,
        List<string> refusals)
    {
        var vanishedTables = registry.Live("table")
            .Where(row => !claimedTables.ContainsKey(row.Id))
            .Select(row => row.Name)
            .ToArray();

        if (vanishedTables.Length > 0)
        {
            foreach (var table in schema.Tables)
            {
                if (!tables.TryGetValue(table.Name, out var resolved)
                    || !ids.Assigned.Contains(("table", 0, resolved.Id))
                    || dropAdd.Contains(table.Name))
                    continue;

                refusals.Add(
                    $"Table '{table.Name}' is new while {string.Join(", ", vanishedTables.Select(name => $"'{name}'"))} "
                    + $"disappeared from the schema. A rename keeps its \"$id\"; if '{table.Name}' really replaces "
                    + $"them, run again with --drop-add {table.Name}.");
            }
        }

        foreach (var table in schema.Tables)
        {
            if (!tables.TryGetValue(table.Name, out var resolved))
                continue;

            var vanished = registry.Live("column")
                .Where(row => row.TableId == resolved.Id && !claimedColumns.ContainsKey((resolved.Id, row.Id)))
                .Select(row => row.Name)
                .ToArray();

            if (vanished.Length == 0)
                continue;

            foreach (var column in table.Columns)
            {
                if (!columns.TryGetValue((table.Name, column.Name), out var resolvedColumn)
                    || !ids.Assigned.Contains(("column", resolved.Id, resolvedColumn.Id))
                    || dropAdd.Contains($"{table.Name}.{column.Name}"))
                    continue;

                refusals.Add(
                    $"Column '{table.Name}.{column.Name}' is new while "
                    + $"{string.Join(", ", vanished.Select(name => $"'{table.Name}.{name}'"))} disappeared from the schema. "
                    + "A rename keeps its \"$id\"; if this is really a different column, run again with "
                    + $"--drop-add {table.Name}.{column.Name}.");
            }
        }
    }
}

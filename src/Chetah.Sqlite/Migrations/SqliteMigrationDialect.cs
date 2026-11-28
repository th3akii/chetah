using Chetah.Schemas;

namespace Chetah.Db;

/// <summary>SQLite spelling for the migration plan.
/// <para>SQLite's <c>ALTER TABLE</c> can add, drop and rename columns and rename tables; everything else
/// (a type, nullability, default, key or foreign key change, identity) needs the table rebuilt. The diff
/// asks for those changes one statement each, so the dialect answers them with a
/// <see cref="RebuildMarker"/> comment, and <see cref="Finalize"/> replaces every table's markers with
/// one rebuild: the 12-step procedure from https://www.sqlite.org/lang_altertable.html#otheralter. A
/// marker is a comment, so it stays in the recorded SQL as the description of why the rebuild ran
/// and is skipped when the SQL is executed.</para></summary>
internal sealed class SqliteMigrationDialect : IMigrationDialect
{
    public static readonly SqliteMigrationDialect Instance = new();

    internal const string RebuildMarker = "-- rebuild ";

    private const string ScratchPrefix = SqliteCatalog.InternalPrefix + "new_";

    public string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    public CatalogState DesiredCatalog(Schema schema)
    {
        var tables = new List<TableState>();
        var constraints = new List<ConstraintState>();
        var indexes = new List<IndexState>();

        foreach (var table in schema.Tables)
        {
            var primaryKey = table.PrimaryKey
                ?? (table.Columns.FirstOrDefault(column => column.PrimaryKey) is { } columnKey
                    ? new PrimaryKeySchema($"{table.Name}_pkey", [columnKey.Name])
                    : null);

            tables.Add(new TableState(
                table.Name,
                table.Columns.Select(column => ToState(column, schema, primaryKey)).ToArray()));

            if (primaryKey is not null)
                constraints.Add(new ConstraintState(primaryKey.Name, "p", table.Name, primaryKey.Columns));

            var uniqueColumns = new List<IReadOnlyList<string>>();
            foreach (var column in table.Columns.Where(column => column.Unique))
                uniqueColumns.Add([column.Name]);
            foreach (var uniqueKey in table.UniqueKeys ?? [])
            {
                if (!uniqueColumns.Any(existing => existing.SequenceEqual(uniqueKey.Columns, StringComparer.Ordinal)))
                    uniqueColumns.Add(uniqueKey.Columns);
            }

            var declaredUniqueNames = (table.UniqueKeys ?? [])
                .ToDictionary(unique => string.Join(",", unique.Columns), unique => unique.Name, StringComparer.Ordinal);

            foreach (var columns in uniqueColumns)
            {
                constraints.Add(new ConstraintState(
                    declaredUniqueNames.GetValueOrDefault(string.Join(",", columns), $"{table.Name}_{string.Join("_", columns)}_key"),
                    "u",
                    table.Name,
                    columns));
            }

            foreach (var foreignKey in table.ForeignKeys ?? [])
            {
                constraints.Add(new ConstraintState(
                    foreignKey.Name,
                    "f",
                    table.Name,
                    foreignKey.Columns,
                    foreignKey.RefTable,
                    foreignKey.RefColumns,
                    foreignKey.OnDelete.ToLowerInvariant(),
                    foreignKey.OnUpdate.ToLowerInvariant()));
            }

            foreach (var index in table.Indexes ?? [])
                indexes.Add(new IndexState(index.Name, table.Name, index.Keys.Select(key => key.Column!).ToArray(), index.Unique));
        }

        return new CatalogState(tables, null, constraints, indexes);
    }

    private static ColumnState ToState(ColumnSchema column, Schema schema, PrimaryKeySchema? primaryKey)
    {
        var type = SqliteTypes.FromSchema(column.Type.SqlType, schema) ?? column.Type.SqlType;
        string? emitted = null;
        if (column.Default is not null)
            emitted = SqliteDefaults.Map(column.Default.Sql, type, out _);

        return new ColumnState(
            column.Name,
            type,
            column.Identity is not null || !column.Nullable || primaryKey?.Columns.Contains(column.Name) == true,
            SqliteDefaults.Normalize(emitted),
            column.Identity is not null,
            emitted);
    }

    public IReadOnlyList<string> Unsupported(Schema schema)
    {
        var problems = new List<string>();

        foreach (var table in schema.Tables)
        {
            var tablePath = $"tables.{table.Name}";

            if (table.Schema != "public")
                problems.Add($"{tablePath}.schema: SQLite has no schemas; only the default (public) can be migrated.");
            if (SqliteCatalog.IsInternal(table.Name))
                problems.Add($"{tablePath}: names starting with 'sqlite_' or '{SqliteCatalog.InternalPrefix}' are reserved.");

            var primaryKey = table.PrimaryKey?.Columns
                ?? table.Columns.Where(column => column.PrimaryKey).Select(column => column.Name).ToArray();

            foreach (var column in table.Columns)
            {
                var path = $"{tablePath}.columns.{column.Name}";

                if (column.Generated is not null)
                    problems.Add($"{path}.generated: generated column expressions are PostgreSQL SQL and are not translated; "
                        + "SQLite generated columns are not migrated.");

                if (column.Identity is { IsShorthand: false })
                    problems.Add($"{path}.identity: only \"identity\": true is migrated; generation ALWAYS, start and increment are not.");

                var type = SqliteTypes.FromSchema(column.Type.SqlType, schema);
                if (type is null)
                {
                    problems.Add($"{path}.type: '{column.Type.SqlType}' has no SQLite storage convention. Supported: {SqliteTypes.Supported}.");
                    continue;
                }

                if (column.Identity is not null
                    && (type != SqliteTypes.Integer || !primaryKey.SequenceEqual([column.Name], StringComparer.Ordinal)))
                    problems.Add($"{path}.identity: SQLite can only generate values for an integer column that is the table's "
                        + "sole primary key (INTEGER PRIMARY KEY AUTOINCREMENT).");

                if (column.Default is not null)
                {
                    if (column.Identity is not null)
                        problems.Add($"{path}.default: an identity column takes no default.");
                    else if (SqliteDefaults.Map(column.Default.Sql, type, out var problem) is null)
                        problems.Add($"{path}.default: {problem}.");
                }
            }

            foreach (var check in table.Checks ?? [])
                problems.Add($"{tablePath}.checks: check constraint '{check.Name}' is PostgreSQL SQL and is not translated or managed on SQLite.");

            foreach (var unique in table.UniqueKeys ?? [])
            {
                if (unique.NullsNotDistinct)
                    problems.Add($"{tablePath}.unique: NULLS NOT DISTINCT is not supported by SQLite.");
            }

            foreach (var foreignKey in table.ForeignKeys ?? [])
            {
                var path = $"{tablePath}.foreignKeys.{foreignKey.Name}";
                if (foreignKey.Match != "SIMPLE")
                    problems.Add($"{path}: MATCH {foreignKey.Match} is parsed but not enforced by SQLite.");
                if (foreignKey.Deferrable)
                    problems.Add($"{path}: deferrable foreign keys cannot be read back from SQLite's catalog, so they are not migrated.");
                if (foreignKey.RefTable.Contains('.'))
                    problems.Add($"{path}: SQLite has no schemas; '{foreignKey.RefTable}' cannot be referenced.");
            }

            foreach (var index in table.Indexes ?? [])
            {
                var path = $"{tablePath}.indexes";

                if (index.Keys.Any(key => key.Column is null
                    || key.Expression is not null
                    || key.Direction != "asc"
                    || key.Nulls is not null
                    || key.Opclass is not null))
                    problems.Add($"{path}: index '{index.Name}' uses expressions, ordering or operator classes, which are not migrated on SQLite.");

                if (index.Method != "btree")
                    problems.Add($"{path}: index '{index.Name}' uses access method '{index.Method}', which SQLite does not have.");

                if (index.Where is not null)
                    problems.Add($"{path}: index '{index.Name}' is partial (\"where\"), which is not migrated on SQLite.");

                if (index.Include is { Count: > 0 })
                    problems.Add($"{path}: index '{index.Name}' has covering columns (\"include\"), which SQLite does not have.");

                if (index.NullsNotDistinct)
                    problems.Add($"{path}: index '{index.Name}' uses NULLS NOT DISTINCT, which SQLite does not have.");
            }
        }

        foreach (var type in schema.Enums ?? [])
        {
            if (type.Schema != "public")
                problems.Add($"enums.{type.Name}: SQLite has no schemas; only enums in the default schema (public) can be used.");
        }

        foreach (var sequence in schema.Sequences ?? [])
            problems.Add($"sequences.{sequence.Name}: SQLite has no sequences (use an identity column).");

        foreach (var view in schema.Views ?? [])
            problems.Add($"views.{view.Name}: view queries are PostgreSQL SQL and are not translated or managed on SQLite.");

        foreach (var view in schema.MaterializedViews ?? [])
            problems.Add($"materializedViews.{view.Name}: SQLite has no materialized views.");

        return problems;
    }

    public bool IsWidening(string live, string declared) => SqliteTypes.IsWidening(live, declared);

    public string CreateTable(TableState table, IReadOnlyList<ConstraintState> constraints) =>
        CreateTableAs(table.Name, table, constraints);

    private string CreateTableAs(string name, TableState table, IReadOnlyList<ConstraintState> constraints)
    {
        var identity = table.Columns.FirstOrDefault(column => column.Identity);
        var parts = table.Columns.Select(column => ColumnDefinition(column, column.Identity)).ToList();

        foreach (var constraint in constraints)
        {
            switch (constraint.Kind)
            {
                case "p" when identity is null:
                    parts.Add($"CONSTRAINT {Quote(constraint.Name)} PRIMARY KEY ({QuoteList(constraint.Columns)})");
                    break;
                case "u":
                    parts.Add($"CONSTRAINT {Quote(constraint.Name)} UNIQUE ({QuoteList(constraint.Columns)})");
                    break;
                case "f":
                    parts.Add($"CONSTRAINT {Quote(constraint.Name)} FOREIGN KEY ({QuoteList(constraint.Columns)}) "
                        + $"REFERENCES {Quote(constraint.RefTable!)} ({QuoteList(constraint.RefColumns ?? [])})"
                        + Actions(constraint));
                    break;
            }
        }

        return $"CREATE TABLE {Quote(name)} (\n    " + string.Join(",\n    ", parts) + "\n)";
    }

    private string ColumnDefinition(ColumnState column, bool identity) =>
        $"{Quote(column.Name)} {SqliteTypes.Declared(column.Type)}"
        + (column.NotNull ? " NOT NULL" : "")
        + (identity ? " PRIMARY KEY AUTOINCREMENT" : "")
        + (column.Default is null ? "" : $" DEFAULT {column.EmittingDefault}")
        + (SqliteTypes.EnumValues(column.Type) is { } labels
            ? $" CHECK ({Quote(column.Name)} IN ({string.Join(", ", labels.Select(SqliteTypes.Literal))}))"
            : "");

    /// <summary>A column SQLite can add in place: no key, not NOT NULL without a constant default, and
    /// no expression default (ADD COLUMN accepts constants only).</summary>
    private static bool CanAddInPlace(ColumnState column) =>
        !column.Identity
        && !(column.NotNull && column.Default is null)
        && !(column.EmittingDefault is { } emitted && SqliteDefaults.IsExpression(emitted));

    public string AddColumn(string table, ColumnState column) =>
        CanAddInPlace(column)
            ? $"ALTER TABLE {Quote(table)} ADD COLUMN {ColumnDefinition(column, false)}"
            : Marker(table, $"add column {Quote(column.Name)}");

    public string AlterColumnType(string table, ColumnState column) =>
        Marker(table, $"change column {Quote(column.Name)} to type {column.Type}");

    public string SetDefault(string table, ColumnState column) =>
        Marker(table, $"set default of column {Quote(column.Name)} to {column.EmittingDefault}");

    public string DropDefault(string table, string column) =>
        Marker(table, $"drop default of column {Quote(column)}");

    public string SetNotNull(string table, string column) =>
        Marker(table, $"make column {Quote(column)} NOT NULL");

    public string DropNotNull(string table, string column) =>
        Marker(table, $"make column {Quote(column)} nullable");

    public string AddIdentity(string table, string column) =>
        Marker(table, $"make column {Quote(column)} INTEGER PRIMARY KEY AUTOINCREMENT");

    public string DropIdentity(string table, string column) =>
        Marker(table, $"remove AUTOINCREMENT from column {Quote(column)}");

    public string DropColumn(string table, string column) =>
        $"ALTER TABLE {Quote(table)} DROP COLUMN {Quote(column)}";

    public string DropTable(string table) => $"DROP TABLE {Quote(table)}";

    public string DropConstraint(string table, string name) =>
        Marker(table, $"drop constraint {Quote(name)}");

    public string AddConstraint(ConstraintState constraint) =>
        Marker(constraint.Table, $"add {constraint.Kind switch { "p" => "primary key", "u" => "unique constraint", _ => "foreign key" }} "
            + $"{Quote(constraint.Name)} ({string.Join(", ", constraint.Columns.Select(Quote))})");

    public string CreateIndex(IndexState index) =>
        $"CREATE {(index.Unique ? "UNIQUE " : "")}INDEX {Quote(index.Name)} ON {Quote(index.Table)} ({QuoteList(index.Columns)})";

    public string DropIndex(string name) => $"DROP INDEX {Quote(name)}";

    public string RenameTable(string table, string newName) =>
        $"ALTER TABLE {Quote(table)} RENAME TO {Quote(newName)}";

    public string RenameColumn(string table, string column, string newName) =>
        $"ALTER TABLE {Quote(table)} RENAME COLUMN {Quote(column)} TO {Quote(newName)}";

    public string AddNotNullRefusal(string table) =>
        $"{Quote(table)} already has rows, and a NOT NULL column without a default cannot be added to them: "
        + "declare a \"default\", or add the column as nullable, fill it, then make it NOT NULL";

    public string SetNotNullRefusal(string table, string column) =>
        $"{Quote(table)}.{Quote(column)} already contains NULLs, so it cannot be made NOT NULL: "
        + "fill or delete those rows first, or declare the column nullable";

    private static string Marker(string table, string description) =>
        $"{RebuildMarker}\"{table.Replace("\"", "\"\"")}\": {description.ReplaceLineEndings(" ")}";

    private static bool IsMarker(Operation operation) =>
        operation.Statement.StartsWith(RebuildMarker, StringComparison.Ordinal);

    /// <summary>Turns each table's rebuild markers into one rebuild. A table created by the same plan
    /// already carries its keys and foreign keys inline, and a table the plan drops needs no change at all,
    /// so the markers there only record what the table declaration already says.</summary>
    public MigrationPlan Finalize(MigrationPlan plan, CatalogState desired, CatalogState live, ResolvedIdentities? identities)
    {
        var created = plan.Operations
            .Where(operation => operation.Target?.Kind == OperationKinds.CreateTable)
            .Select(operation => operation.Target!.Table)
            .ToHashSet(StringComparer.Ordinal);

        var rebuilt = new List<string>();
        foreach (var operation in plan.Operations.Where(IsMarker))
        {
            var table = operation.Target!.Table;
            if (desired.Table(table) is not null && !created.Contains(table) && !rebuilt.Contains(table))
                rebuilt.Add(table);
        }

        if (rebuilt.Count == 0 && !plan.Operations.Any(IsMarker))
            return plan;

        var result = new List<Operation>();
        var started = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in plan.Operations)
        {
            var table = operation.Target?.Table;
            if (table is null || !rebuilt.Contains(table))
            {
                // A marker outside a rebuild: the statement it stood for is part of CREATE TABLE or goes with DROP TABLE.
                result.Add(IsMarker(operation) ? operation with { Statement = "-- " + operation.Statement[RebuildMarker.Length..] + " (part of the table's own CREATE/DROP)" } : operation);
                continue;
            }

            var kind = operation.Target!.Kind;
            if (IsMarker(operation))
            {
                var first = started.Add(table);
                var marker = first ? operation with { Refusal = operation.Refusal ?? BlockedRebuild(table, desired, live, identities) } : operation;
                result.Add(marker);
                if (first)
                    result.AddRange(Rebuild(table, desired, live, identities));
            }
            else if (kind is OperationKinds.AddColumn or OperationKinds.DropColumn or OperationKinds.CreateIndex or OperationKinds.DropIndex)
            {
                // The rebuild builds the table as declared, columns and indexes included.
                result.Add(operation with { Statement = $"-- {operation.Statement} (done by the rebuild of {Quote(table)})" });
            }
            else
            {
                result.Add(operation);
            }
        }

        return new MigrationPlan(result);
    }

    private static string LiveName(string table, ResolvedIdentities? identities) =>
        identities?.Tables.GetValueOrDefault(table)?.LiveName ?? table;

    /// <summary>A rebuild recreates the table, its columns, keys and indexes. Triggers and indexes the
    /// catalog cannot describe belong to the old table and would vanish with it, so they stop the rebuild.</summary>
    private string? BlockedRebuild(string table, CatalogState desired, CatalogState live, ResolvedIdentities? identities)
    {
        var attached = live.Foreign
            .Where(item => item.Table == LiveName(table, identities) && item.Kind is "trigger" or "index")
            .Select(item => $"{item.Kind} {Quote(item.Name)}")
            .ToArray();

        return attached.Length == 0
            ? null
            : $"{Quote(table)} must be rebuilt, which would silently drop {string.Join(", ", attached)}: "
                + "drop or recreate them by hand, or change the table without a rebuild";
    }

    private IEnumerable<Operation> Rebuild(string table, CatalogState desired, CatalogState live, ResolvedIdentities? identities)
    {
        var target = desired.Table(table)!;
        var scratch = ScratchPrefix + table;
        var source = live.Table(LiveName(table, identities));

        // Live column names as they are once the plan's renames ran.
        var present = (source?.Columns ?? [])
            .Select(column => target.Columns.FirstOrDefault(declared =>
                identities?.Columns.GetValueOrDefault((table, declared.Name))?.LiveName == column.Name)?.Name ?? column.Name)
            .ToHashSet(StringComparer.Ordinal);
        var shared = target.Columns.Where(column => present.Contains(column.Name)).Select(column => column.Name).ToArray();
        var keepsSequence = source?.Columns.Any(column => column.Identity) == true && target.Columns.Any(column => column.Identity);

        var statements = new List<string>
        {
            // Views and triggers elsewhere that mention the table must survive the drop; the legacy rename does
            // not re-validate them (https://www.sqlite.org/pragma.html#pragma_legacy_alter_table).
            "PRAGMA legacy_alter_table = ON",
            CreateTableAs(scratch, target, desired.ScopedConstraints.Where(constraint => constraint.Table == table).ToArray()),
        };

        if (shared.Length > 0)
            statements.Add($"INSERT INTO {Quote(scratch)} ({QuoteList(shared)}) SELECT {QuoteList(shared)} FROM {Quote(table)}");

        if (keepsSequence)
        {
            // AUTOINCREMENT's high-water mark lives in sqlite_sequence and is not copied by INSERT ... SELECT.
            statements.Add($"DELETE FROM sqlite_sequence WHERE name = {SqliteTypes.Literal(scratch)}");
            statements.Add($"INSERT INTO sqlite_sequence (name, seq) SELECT {SqliteTypes.Literal(scratch)}, seq FROM sqlite_sequence WHERE name = {SqliteTypes.Literal(table)}");
        }

        statements.Add($"DROP TABLE {Quote(table)}");
        statements.Add($"ALTER TABLE {Quote(scratch)} RENAME TO {Quote(table)}");
        statements.AddRange(desired.ScopedIndexes.Where(index => index.Table == table).Select(CreateIndex));
        statements.Add("PRAGMA legacy_alter_table = OFF");

        return statements.Select(statement => new Operation(statement, $"rebuild_{table}", null));
    }

    private static string Actions(ConstraintState constraint) =>
        (constraint.OnDelete == "no action" ? "" : $" ON DELETE {constraint.OnDelete.ToUpperInvariant()}")
        + (constraint.OnUpdate == "no action" ? "" : $" ON UPDATE {constraint.OnUpdate.ToUpperInvariant()}");

    private string QuoteList(IEnumerable<string> identifiers) => string.Join(", ", identifiers.Select(Quote));
}

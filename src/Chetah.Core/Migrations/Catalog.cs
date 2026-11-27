using System.Text.Json.Serialization;

namespace Chetah.Db;

/// <summary>One column as either the schema file's desired state or the live catalog state,
/// reduced to the facts a diff can act on. <see cref="Default"/> is already normalized so the two
/// sides compare as written rather than as the database prints them.</summary>
internal sealed record ColumnState(
    string Name,
    string Type,
    bool NotNull,
    string? Default = null,
    bool Identity = false,
    string? RawDefault = null)
{
    /// <summary>The default as written, for DDL. <see cref="Default"/> is a comparison form — casts
    /// stripped, whitespace collapsed — and emitting it would change what the database stores.</summary>
    [JsonIgnore]
    public string? EmittingDefault => RawDefault ?? Default;
}

internal sealed record TableState(string Name, IReadOnlyList<ColumnState> Columns)
{
    public ColumnState? Column(string name) => Columns.FirstOrDefault(column => column.Name == name);
}

/// <summary>A constraint or index the schema file does not express. Identified only so a plan can
/// refuse to remove it: PostgreSQL drops attached objects silently when their column or table goes.</summary>
internal sealed record ForeignObject(string Table, string? Column, string Kind, string Name);

/// <summary>A relation the schema file cannot describe either way: a partitioned table
/// (<c>relkind = 'p'</c>) or one of its partitions. The partitioning clause has no declaration, so
/// the relation is never read as a table — never diffed column by column and never dropped — and a
/// declared table of the same name is refused instead of planned as <c>CREATE TABLE</c>.</summary>
internal sealed record UnexpressibleRelation(string Name, string Kind);

/// <summary>A constraint the schema file can express: primary key (<c>p</c>), unique (<c>u</c>) or
/// foreign key (<c>f</c>). Matching is by definition — kind, columns, reference target and
/// referential actions — so a hand-named constraint does not churn on every apply.</summary>
internal sealed record ConstraintState(
    string Name,
    string Kind,
    string Table,
    IReadOnlyList<string> Columns,
    string? RefTable = null,
    IReadOnlyList<string>? RefColumns = null,
    string OnDelete = "no action",
    string OnUpdate = "no action",
    string Match = "simple",
    bool Deferrable = false,
    bool InitiallyDeferred = false);

/// <summary>A standalone index: not backing any constraint, matched by columns and uniqueness.</summary>
internal sealed record IndexState(string Name, string Table, IReadOnlyList<string> Columns, bool Unique);

internal sealed record CatalogState(
    IReadOnlyList<TableState> Tables,
    IReadOnlyList<ForeignObject>? ForeignObjects = null,
    IReadOnlyList<ConstraintState>? Constraints = null,
    IReadOnlyList<IndexState>? Indexes = null)
{
    public TableState? Table(string name) => Tables.FirstOrDefault(table => table.Name == name);

    [JsonIgnore]
    public IReadOnlyList<ForeignObject> Foreign => ForeignObjects ?? [];

    [JsonIgnore]
    public IReadOnlyList<ConstraintState> ScopedConstraints => Constraints ?? [];

    [JsonIgnore]
    public IReadOnlyList<IndexState> ScopedIndexes => Indexes ?? [];

    /// <summary>Relations present in the live schema that no declaration describes. Set by the
    /// catalog reader only and never serialized: a snapshot describes the state a migration
    /// produced, while this is a fact about the database that was just read.</summary>
    [JsonIgnore]
    public IReadOnlyList<UnexpressibleRelation> Unexpressible { get; init; } = [];
}

internal static class CatalogDefaults
{
    /// <summary>The normalized default of every column, in the shape the identity registry records
    /// and the drift check compares.</summary>
    public static IReadOnlyDictionary<(string Table, string Column), string?> Of(CatalogState catalog) =>
        catalog.Tables
            .SelectMany(table => table.Columns.Select(column => (Table: table.Name, column.Name, column.Default)))
            .ToDictionary(entry => (entry.Table, entry.Name), entry => entry.Default);
}

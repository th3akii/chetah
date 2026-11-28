using System.Data.Common;
using Chetah.Schemas;

namespace Chetah.Db;

/// <summary>Everything the migration runner needs from a database engine. Catalogs, DDL, metadata
/// storage, locking and error classification are provider decisions; the engine only sequences
/// them.</summary>
internal interface IMigrationProvider
{
    IMigrationDialect Dialect { get; }

    IMigrationErrorClassifier Errors { get; }

    /// <summary>Opens a connection and prepares it for a run: the engine's own settings (for
    /// PostgreSQL, the pinned search path) and the application schema introspection reads.</summary>
    Task<DbConnection> OpenAsync(CancellationToken cancellationToken);

    /// <summary>Exclusive migration lock held for the whole run; released when the connection ends.</summary>
    Task AcquireLockAsync(DbConnection connection, CancellationToken cancellationToken);

    Task ReleaseLockAsync(DbConnection connection);

    /// <summary>A transaction that either applies a migration's statements and its recorded state
    /// together, or leaves both untouched.</summary>
    Task<DbTransaction> BeginTransactionAsync(DbConnection connection, CancellationToken cancellationToken);

    Task ExecuteAsync(DbConnection connection, DbTransaction? transaction, string sql, CancellationToken cancellationToken);

    /// <summary>Creates the provider's internal metadata (schema, tables) if it is missing, and
    /// migrates metadata from an older location. Never called by a read-only run.</summary>
    Task EnsureMetadataAsync(DbConnection connection, CancellationToken cancellationToken);

    Task<CatalogState> ReadCatalogAsync(DbConnection connection, CancellationToken cancellationToken);

    Task<IReadOnlyDictionary<(string Table, string Column), string?>> ReadDefaultsAsync(
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken);

    Task<Dictionary<string, string>> ReadAppliedAsync(DbConnection connection, CancellationToken cancellationToken);

    Task RecordAppliedAsync(
        DbConnection connection,
        DbTransaction? transaction,
        JournalEntry entry,
        CancellationToken cancellationToken);

    Task<IdentityRegistry> ReadIdentitiesAsync(
        DbConnection connection,
        DbTransaction? transaction,
        CancellationToken cancellationToken);

    Task SynchronizeIdentitiesAsync(
        DbConnection connection,
        DbTransaction transaction,
        CatalogState desired,
        SchemaIds ids,
        IReadOnlyDictionary<(string Table, string Column), string?> applied,
        IdentityRegistry registry,
        CancellationToken cancellationToken,
        bool recordDeclarations = true);

    /// <summary>Whether an existing column holds NULLs, asked only when a change needs it.</summary>
    Task<bool> HasNullsAsync(DbConnection connection, string table, string column, CancellationToken cancellationToken);

    /// <summary>Whether an existing table holds rows, asked only when a change needs it.</summary>
    Task<bool> HasRowsAsync(DbConnection connection, string table, CancellationToken cancellationToken);
}

/// <summary>How a provider's exceptions map onto the runner's outcomes, so front ends never catch
/// a driver exception type themselves.</summary>
internal interface IMigrationErrorClassifier
{
    bool IsDatabaseError(Exception exception);

    /// <summary>A connection string the provider's own builder rejects, before any I/O.</summary>
    bool IsInvalidConnectionString(Exception exception);
}

/// <summary>The SQL a provider emits for the plan, plus the schema-file translations that only it
/// can make: declared type spelling, default normalization and the set of declarations it can
/// actually execute. The diff algorithm decides what changed; the dialect decides how it is
/// spelled.</summary>
internal interface IMigrationDialect
{
    string Quote(string identifier);

    /// <summary>The schema file's declarations in catalog form, so both sides of a diff use the
    /// provider's own type and default vocabulary.</summary>
    CatalogState DesiredCatalog(Schema schema);

    /// <summary>Declarations the provider cannot execute. Anything returned refuses the run; nothing
    /// is silently skipped.</summary>
    IReadOnlyList<string> Unsupported(Schema schema);

    /// <summary>Whether a live type can be changed to the declared one without losing data.</summary>
    bool IsWidening(string live, string declared);

    string CreateTable(TableState table, IReadOnlyList<ConstraintState> constraints);

    string AddColumn(string table, ColumnState column);

    string AlterColumnType(string table, ColumnState column);

    string SetDefault(string table, ColumnState column);

    string DropDefault(string table, string column);

    string SetNotNull(string table, string column);

    string DropNotNull(string table, string column);

    string AddIdentity(string table, string column);

    string DropIdentity(string table, string column);

    string DropColumn(string table, string column);

    string DropTable(string table);

    string DropConstraint(string table, string name);

    string AddConstraint(ConstraintState constraint);

    string CreateIndex(IndexState index);

    string DropIndex(string name);

    string RenameTable(string table, string newName);

    string RenameColumn(string table, string column, string newName);

    /// <summary>Why a NOT NULL column without a default cannot be added to a populated table.</summary>
    string AddNotNullRefusal(string table);

    /// <summary>Why a column that already holds NULLs cannot be made NOT NULL.</summary>
    string SetNotNullRefusal(string table, string column);

    /// <summary>Lets a dialect rewrite the diff's statement-per-change plan before it is shown,
    /// recorded and executed. A database that cannot express every change as one statement (SQLite
    /// rebuilds a table to change a column) coalesces them here. <paramref name="live"/> is the catalog
    /// as read, before any rename in the plan ran; <paramref name="identities"/> maps declared names back
    /// to the names <paramref name="live"/> still uses. The default keeps the plan as computed.</summary>
    MigrationPlan Finalize(MigrationPlan plan, CatalogState desired, CatalogState live, ResolvedIdentities? identities) => plan;
}

namespace Chetah.Sqlite;

/// <summary>
/// Executes compiled queries against a local SQLite database (file, existing file, or named shared in-memory).
/// Dispose it to close the keep-alive connection of a shared in-memory database and release pooled file handles.
/// </summary>
public sealed class SqliteDb : ChetahDb, IDisposable, IAsyncDisposable
{
    private readonly SqliteProvider _provider;

    public SqliteDb(string connectionString) : this(connectionString, null) { }

    /// <summary>
    /// <paramref name="bindings"/> is the generated registry (ChetahSchema.Bindings) that lets
    /// <see cref="ChetahDb.Select{T}"/> resolve a model type to its table information.
    /// </summary>
    public SqliteDb(string connectionString, IReadOnlyDictionary<Type, ITableBinding>? bindings)
        : this(new SqliteProvider(connectionString), bindings)
    {
    }

    private SqliteDb(SqliteProvider provider, IReadOnlyDictionary<Type, ITableBinding>? bindings)
        : base(provider, bindings)
    {
        _provider = provider;
    }

    public void Dispose() => _provider.Dispose();

    public ValueTask DisposeAsync() => _provider.DisposeAsync();
}

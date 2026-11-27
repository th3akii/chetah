using Chetah;

namespace Chetah.Postgres;

/// <summary>Executes compiled queries against a PostgreSQL database.</summary>
public sealed class PostgresDb : ChetahDb
{
    public PostgresDb(string connectionString) : this(connectionString, null) { }

    /// <summary>
    /// <paramref name="bindings"/> is the generated registry (ChetahSchema.Bindings)
    /// that lets <see cref="ChetahDb.Select{T}"/> resolve a model type to its table information.
    /// Without it, use QueryAsync with explicit queries.
    /// </summary>
    public PostgresDb(string connectionString, IReadOnlyDictionary<Type, ITableBinding>? bindings)
        : base(new PostgresProvider(connectionString), bindings)
    {
    }
}

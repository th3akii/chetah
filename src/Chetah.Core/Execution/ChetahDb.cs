using System.Data;
using System.Data.Common;

namespace Chetah;

/// <summary>
/// Shared execution of compiled statements over an ADO.NET provider. A subclass only chooses the
/// provider; the builders, parameter handling and row mapping are the same for every database.
/// </summary>
public class ChetahDb
{
    private readonly DatabaseProvider _provider;
    private readonly IReadOnlyDictionary<Type, ITableBinding>? _bindings;
    private readonly DbConnection? _connection;
    private readonly DbTransaction? _transaction;

    protected ChetahDb(DatabaseProvider provider, IReadOnlyDictionary<Type, ITableBinding>? bindings)
        : this(provider, bindings, null, null)
    {
    }

    /// <summary>A database whose statements run on an existing connection and transaction.</summary>
    private protected ChetahDb(
        DatabaseProvider provider,
        IReadOnlyDictionary<Type, ITableBinding>? bindings,
        DbConnection? connection,
        DbTransaction? transaction)
    {
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _bindings = bindings;
        _connection = connection;
        _transaction = transaction;
    }

    internal ISqlCompiler Compiler => _provider.Compiler;

    /// <summary>Starts an unfiltered SELECT returning the registered model T.</summary>
    public TypedSelectQuery<T> Select<T>() => new(this, Resolve<T>());

    /// <summary>Starts an INSERT into the table registered for model T.</summary>
    public TypedInsertQuery<T> Insert<T>() => new(this, Resolve<T>());

    /// <summary>Starts an UPDATE of the table registered for model T.</summary>
    public TypedUpdateQuery<T> Update<T>() => new(this, Resolve<T>());

    /// <summary>Starts a DELETE of the table registered for model T.</summary>
    public TypedDeleteQuery<T> Delete<T>() => new(this, Resolve<T>());

    internal TableBinding<T> Resolve<T>()
    {
        if (_bindings is not null && _bindings.TryGetValue(typeof(T), out var binding))
        {
            if (binding is TableBinding<T> typed)
                return typed;

            throw new InvalidOperationException($"The table registered for {typeof(T).Name} maps rows to a different model type.");
        }

        throw new InvalidOperationException(
            $"No table binding registered for {typeof(T).Name}. "
            + "Construct the database with the generated registry, ChetahSchema.Bindings. "
            + "Alternatively query explicitly with QueryAsync.");
    }

    /// <summary>Runs the query and maps each row with the supplied delegate.</summary>
    public Task<IReadOnlyList<T>> QueryAsync<T>(
        SelectQuery query,
        Func<DbDataReader, T> map,
        CancellationToken cancellationToken = default)
        => ExecuteAsync(Compiler.Compile(query), map, cancellationToken);

    internal async Task<IReadOnlyList<T>> ExecuteAsync<T>(
        CompiledQuery query,
        Func<DbDataReader, T> map,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(map);
        var parameters = _provider.ResolveParameters(query);

        var owned = _connection is null;
        var connection = _connection ?? await _provider.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = CreateCommand(connection, query, parameters);
            await using var reader = _provider.WrapReader(await command.ExecuteReaderAsync(cancellationToken));

            var rows = new List<T>();
            while (await reader.ReadAsync(cancellationToken))
                rows.Add(map(reader));

            return rows;
        }
        finally
        {
            if (owned)
                await connection.DisposeAsync();
        }
    }

    /// <summary>Executes a statement that returns an affected-row count, such as INSERT without RETURNING.</summary>
    internal async Task<int> ExecuteNonQueryAsync(CompiledQuery query, CancellationToken cancellationToken)
    {
        var parameters = _provider.ResolveParameters(query);

        var owned = _connection is null;
        var connection = _connection ?? await _provider.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = CreateCommand(connection, query, parameters);
            return await command.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            if (owned)
                await connection.DisposeAsync();
        }
    }

    /// <summary>
    /// Starts a transaction on its own connection. Builders started from the returned transaction
    /// run on that connection inside it; disposing the transaction without committing rolls back.
    /// </summary>
    public async Task<ChetahTransaction> BeginTransactionAsync(
        IsolationLevel? isolationLevel = null,
        CancellationToken cancellationToken = default)
    {
        if (_connection is not null)
            throw new InvalidOperationException(
                "This database already runs inside a transaction; use it instead of nesting.");

        var connection = await _provider.OpenConnectionAsync(cancellationToken);
        try
        {
            var transaction = isolationLevel is { } level
                ? await connection.BeginTransactionAsync(level, cancellationToken)
                : await connection.BeginTransactionAsync(cancellationToken);

            return new ChetahTransaction(_provider, _bindings, connection, transaction);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private DbCommand CreateCommand(DbConnection connection, CompiledQuery query, IReadOnlyList<DbParameter> parameters)
    {
        var command = connection.CreateCommand();
        command.CommandText = query.Sql;
        command.Transaction = _transaction;
        _provider.BindParameters(command, parameters);
        return command;
    }
}

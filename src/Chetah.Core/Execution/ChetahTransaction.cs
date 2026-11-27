using System.Data.Common;

namespace Chetah;

/// <summary>
/// A transaction over one connection. Builders started from it run on that connection inside the
/// transaction; committing is explicit, and disposing without committing rolls back and closes the
/// connection.
/// </summary>
public sealed class ChetahTransaction : ChetahDb, IAsyncDisposable
{
    private readonly DbConnection _connection;
    private readonly DbTransaction _transaction;
    private bool _completed;

    internal ChetahTransaction(
        DatabaseProvider provider,
        IReadOnlyDictionary<Type, ITableBinding>? bindings,
        DbConnection connection,
        DbTransaction transaction)
        : base(provider, bindings, connection, transaction)
    {
        _connection = connection;
        _transaction = transaction;
    }

    /// <summary>Publishes the transaction's work.</summary>
    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        await _transaction.CommitAsync(cancellationToken);
        _completed = true;
    }

    /// <summary>Discards the transaction's work.</summary>
    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        await _transaction.RollbackAsync(cancellationToken);
        _completed = true;
    }

    /// <summary>Rolls back unless committed, then closes the transaction's connection.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_completed)
                await RollbackAsync();
        }
        finally
        {
            await _transaction.DisposeAsync();
            await _connection.DisposeAsync();
        }
    }
}

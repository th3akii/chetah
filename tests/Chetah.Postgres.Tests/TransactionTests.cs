using Npgsql;

namespace Chetah.Postgres.Tests;

/// <summary>
/// Transactions are about what the server keeps, so these run against a live database when
/// CHETAH_CONNECTION_STRING is set (same variable the BasicExample uses); they return early
/// otherwise. The in-transaction assertions also prove that builders started from a transaction run
/// on its own connection: another connection cannot see the uncommitted rows.
/// </summary>
public class TransactionTests
{
    private const string TableName = "chetah_tx_rows";

    private static readonly Table Rows = new(TableName, new Column[]
    {
        new Column<int>("id") { IsNullable = false },
    });

    private static readonly IReadOnlyDictionary<Type, ITableBinding> Bindings =
        new Dictionary<Type, ITableBinding>
        {
            [typeof(Row)] = new TableBinding<Row>(
                Rows,
                reader => new Row(reader.GetInt32(reader.GetOrdinal("id"))),
                (reader, offset) => new Row(reader.GetInt32(offset)),
                new Dictionary<string, string>(StringComparer.Ordinal) { [nameof(Row.Id)] = "id" }),
        };

    [Fact]
    public async Task CommitPersistsWritesAndTheTransactionSeesItsOwnRows()
    {
        var connectionString = Environment.GetEnvironmentVariable("CHETAH_CONNECTION_STRING");
        if (connectionString is null)
            return;

        await CreateTable(connectionString);
        try
        {
            var db = new PostgresDb(connectionString, Bindings);

            await using (var transaction = await db.BeginTransactionAsync())
            {
                await transaction.Insert<Row>().Values(new Row(1)).ExecuteAsync();

                Assert.Equal([new Row(1)], await transaction.Select<Row>().ToListAsync());
                // Another connection is outside the transaction, so the row is still invisible there.
                Assert.Empty(await db.Select<Row>().ToListAsync());

                await transaction.CommitAsync();
            }

            Assert.Equal([new Row(1)], await db.Select<Row>().ToListAsync());
        }
        finally
        {
            await DropTable(connectionString);
        }
    }

    [Fact]
    public async Task RollbackDiscardsWrites()
    {
        var connectionString = Environment.GetEnvironmentVariable("CHETAH_CONNECTION_STRING");
        if (connectionString is null)
            return;

        await CreateTable(connectionString);
        try
        {
            var db = new PostgresDb(connectionString, Bindings);

            await using (var transaction = await db.BeginTransactionAsync())
            {
                await transaction.Insert<Row>().Values(new Row(1)).ExecuteAsync();
                await transaction.RollbackAsync();
            }

            Assert.Empty(await db.Select<Row>().ToListAsync());
        }
        finally
        {
            await DropTable(connectionString);
        }
    }

    [Fact]
    public async Task DisposeWithoutCommitDiscardsWrites()
    {
        var connectionString = Environment.GetEnvironmentVariable("CHETAH_CONNECTION_STRING");
        if (connectionString is null)
            return;

        await CreateTable(connectionString);
        try
        {
            var db = new PostgresDb(connectionString, Bindings);

            await using (var transaction = await db.BeginTransactionAsync())
                await transaction.Insert<Row>().Values(new Row(1)).ExecuteAsync();

            Assert.Empty(await db.Select<Row>().ToListAsync());
        }
        finally
        {
            await DropTable(connectionString);
        }
    }

    private static Task CreateTable(string connectionString) =>
        Execute(connectionString, $"CREATE TABLE {TableName} (id integer PRIMARY KEY)");

    private static Task DropTable(string connectionString) =>
        Execute(connectionString, $"DROP TABLE IF EXISTS {TableName}");

    private static async Task Execute(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private sealed record Row(int Id);
}

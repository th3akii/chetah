using System.Data;
using System.Data.Common;
using System.Globalization;
using Microsoft.Data.Sqlite;

namespace Chetah.Sqlite;

/// <summary>
/// SQLite: the SQLite compiler, the storage conventions as parameter binding, and connections from a replaceable
/// factory. Values are bound only as <see cref="DbType.Int64"/> or <see cref="DbType.String"/> (SQLite's
/// INTEGER and TEXT), so any ADO.NET SQLite driver — including a remote libSQL/Turso one — stores the same data:
/// <list type="bullet">
/// <item>bool → 1/0; int and long → INTEGER.</item>
/// <item>Guid → lowercase <c>D</c> text (Microsoft.Data.Sqlite would bind a BLOB).</item>
/// <item>decimal → canonical invariant text without trailing zeros, so equal values have equal text. Precision is kept.</item>
/// <item>DateTime → <c>yyyy-MM-dd HH:mm:ss.FFFFFFF</c> text with the PostgreSQL Kind rules (see <see cref="BindDateTime"/>).</item>
/// </list>
/// </summary>
public sealed class SqliteProvider : DatabaseProvider, IDisposable, IAsyncDisposable
{
    private const string DateTimeFormat = "yyyy-MM-dd HH:mm:ss.FFFFFFF";

    private readonly Func<CancellationToken, ValueTask<DbConnection>> _connect;
    private readonly string? _connectionString;
    private readonly SqliteConnection? _keepAlive;

    /// <summary>
    /// Microsoft.Data.Sqlite with <c>Foreign Keys=True</c> unless the string says otherwise. A named shared
    /// in-memory database (<c>Data Source=name;Mode=Memory;Cache=Shared</c>) lives as long as a connection stays open, so
    /// the provider keeps one open until it is disposed. A private in-memory database (<c>:memory:</c>, or
    /// <c>Mode=Memory</c> without <c>Cache=Shared</c> or a name) is a new empty database on every connection, which
    /// cannot work for a provider that opens a connection per statement: it is refused.
    /// </summary>
    public SqliteProvider(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        var builder = new SqliteConnectionStringBuilder(connectionString);
        var inMemory = IsInMemory(builder);
        if (inMemory && !IsNamedShared(builder))
            throw new NotSupportedException(
                "A private in-memory SQLite database is a new empty database for every connection, and Chetah opens one per "
                + "statement. Use a named shared database: 'Data Source=name;Mode=Memory;Cache=Shared'.");

        builder.ForeignKeys ??= true;
        _connectionString = builder.ToString();
        _connect = OpenDefaultAsync;

        if (inMemory)
        {
            _keepAlive = new SqliteConnection(_connectionString);
            _keepAlive.Open();
        }
    }

    /// <summary>
    /// Connections from <paramref name="connectionFactory"/>, which must return an opened, configured connection (foreign
    /// keys on). This is how a libSQL/Turso driver reuses the compiler, binder and reader normalization.
    /// </summary>
    public SqliteProvider(Func<CancellationToken, ValueTask<DbConnection>> connectionFactory)
    {
        _connect = connectionFactory ?? throw new ArgumentNullException(nameof(connectionFactory));
    }

    public override ISqlCompiler Compiler { get; } = new SqliteSqlCompiler();

    public override ProviderCapabilities Capabilities { get; } = new()
    {
        SupportsReturning = true,
        SupportsUpdateFrom = true,
        SupportsDeleteUsing = false,
    };

    public override ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken) =>
        _connect(cancellationToken);

    private async ValueTask<DbConnection> OpenDefaultAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public override IReadOnlyList<DbParameter> ResolveParameters(CompiledQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.Parameters.Select((parameter, index) => Bind(parameter, $"$p{index + 1}")).ToArray();
    }

    public override void BindParameters(DbCommand command, IReadOnlyList<DbParameter> parameters)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(parameters);

        foreach (var parameter in parameters)
        {
            var target = command.CreateParameter();
            target.ParameterName = parameter.ParameterName;
            target.DbType = parameter.DbType;
            target.Value = parameter.Value;
            command.Parameters.Add(target);
        }
    }

    public override DbDataReader WrapReader(DbDataReader reader) => new SqliteReader(reader);

    private static BoundParameter Bind(CompiledParameter parameter, string name)
    {
        var type = Nullable.GetUnderlyingType(parameter.ClrType) ?? parameter.ClrType;
        var dbType = type == typeof(int) || type == typeof(long) || type == typeof(bool) ? DbType.Int64
            : type == typeof(string) || type == typeof(Guid) || type == typeof(DateTime) || type == typeof(decimal) ? DbType.String
            : throw new NotSupportedException($"Unsupported query parameter type: {type}.");

        object value = parameter.Value switch
        {
            null => DBNull.Value,
            bool flag => flag ? 1L : 0L,
            int number => (long)number,
            long number => number,
            string text => text,
            Guid guid => guid.ToString("D"),
            // Dividing by 1.000…0 drops trailing zeros: 12.50 and 12.5 are one value, hence one text.
            decimal number => (number / 1.0000000000000000000000000000m).ToString(CultureInfo.InvariantCulture),
            DateTime moment => BindDateTime(moment, parameter.TargetColumn),
            var other => throw new NotSupportedException($"Unsupported query parameter value: {other.GetType()}."),
        };

        return new BoundParameter(name, dbType, value);
    }

    /// <summary>
    /// Writes a DateTime so the stored text never depends on the machine's time zone, with the rules of
    /// PostgresProvider: a <c>timestamptz</c> column (or any other known column) stores an instant — Utc as is, Local
    /// converted to UTC, Unspecified refused because it names no instant; a <c>timestamp</c> column stores a wall
    /// clock — Utc and Local give their UTC reading, Unspecified is kept; a value tied to no column (a limit, an
    /// arithmetic operand) is never refused.
    /// </summary>
    private static string BindDateTime(DateTime value, Column? column)
    {
        var storeType = NormalizeStoreType(column?.StoreType);
        var needsInstant = storeType == "timestamptz" || (storeType != "timestamp" && column is not null);
        if (value.Kind == DateTimeKind.Unspecified && needsInstant)
            throw new InvalidOperationException(
                $"Cannot bind a DateTime with Kind=Unspecified to column '{column!.Name}', "
                + (column.StoreType is null
                    ? "whose type is unknown: it could be timestamp or timestamptz."
                    : $"whose type is {column.StoreType}.")
                + " Pass a DateTime with Kind=Utc so the value names an instant.");

        var stored = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;
        return stored.ToString(DateTimeFormat, CultureInfo.InvariantCulture);
    }

    /// <summary>The declared type without modifiers: <c>timestamp(3)</c> is <c>timestamp</c>.</summary>
    private static string? NormalizeStoreType(string? storeType) =>
        storeType?.Split('(')[0].Trim().ToLowerInvariant() switch
        {
            "timestamp with time zone" => "timestamptz",
            "timestamp without time zone" => "timestamp",
            var name => name,
        };

    private static bool IsInMemory(SqliteConnectionStringBuilder builder)
    {
        var source = builder.DataSource;
        return builder.Mode == SqliteOpenMode.Memory
            || source.Length == 0
            || source == ":memory:"
            || source.Contains("mode=memory", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNamedShared(SqliteConnectionStringBuilder builder)
    {
        var source = builder.DataSource;
        return source.Length > 0 && source != ":memory:"
            && (builder.Cache == SqliteCacheMode.Shared || source.Contains("cache=shared", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Closes the keep-alive connection of a shared in-memory database (which then disappears) and drops pooled connections.</summary>
    public void Dispose()
    {
        _keepAlive?.Dispose();
        if (_connectionString is not null)
        {
            using var pooled = new SqliteConnection(_connectionString);
            SqliteConnection.ClearPool(pooled);
        }
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}

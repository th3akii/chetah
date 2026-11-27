using System.Data.Common;
using Npgsql;
using NpgsqlTypes;

namespace Chetah.Postgres;

/// <summary>
/// PostgreSQL over Npgsql: connections plus the parameter type mapping, including the DateTime
/// rules that keep a stored value independent of the server session's TimeZone.
/// </summary>
public sealed class PostgresProvider : DatabaseProvider
{
    private readonly string _connectionString;

    public PostgresProvider(string connectionString)
    {
        ArgumentNullException.ThrowIfNull(connectionString);
        _connectionString = connectionString;
    }

    public override ISqlCompiler Compiler { get; } = new PostgresSqlCompiler();

    public override ProviderCapabilities Capabilities { get; } = new()
    {
        SupportsReturning = true,
        SupportsUpdateFrom = true,
        SupportsDeleteUsing = true,
    };

    public override async ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(_connectionString);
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
        return query.Parameters.Select(Bind).ToArray();
    }

    private static DbParameter Bind(CompiledParameter parameter)
    {
        var type = Nullable.GetUnderlyingType(parameter.ClrType) ?? parameter.ClrType;
        if (type == typeof(DateTime))
            return BindDateTime(parameter);

        var npgsqlType = type == typeof(int) ? NpgsqlDbType.Integer
            : type == typeof(long) ? NpgsqlDbType.Bigint
            : type == typeof(string) ? NpgsqlDbType.Text
            : type == typeof(bool) ? NpgsqlDbType.Boolean
            : type == typeof(Guid) ? NpgsqlDbType.Uuid
            : type == typeof(decimal) ? NpgsqlDbType.Numeric
            : throw new NotSupportedException($"Unsupported query parameter type: {type}.");

        return Parameter(npgsqlType, parameter.Value);
    }

    private static NpgsqlParameter Parameter(NpgsqlDbType type, object? value) =>
        new() { NpgsqlDbType = type, Value = value ?? DBNull.Value };

    /// <summary>
    /// Chooses the provider type a DateTime is written as, so that the stored value never depends on
    /// the server session's TimeZone:
    /// <list type="bullet">
    /// <item><c>timestamptz</c> stores an instant: Utc as is, Local converted to UTC, Unspecified
    /// refused because it names no instant.</item>
    /// <item><c>timestamp</c> stores a wall clock: Utc keeps its UTC reading (Kind made Unspecified,
    /// so the provider does not convert it), Local converted to UTC the same way, Unspecified as is.</item>
    /// <item>A column nothing is known about accepts an instant (Utc/Local become <c>timestamptz</c>)
    /// and refuses Unspecified, which could belong to either type.</item>
    /// <item>A value not tied to a column (an arithmetic operand, a LIMIT) keeps the historical
    /// default: <c>timestamp</c> for Unspecified, <c>timestamptz</c> for a known instant.</item>
    /// </list>
    /// </summary>
    private static DbParameter BindDateTime(CompiledParameter parameter)
    {
        var column = parameter.TargetColumn;
        var storeType = NormalizeStoreType(column?.StoreType);
        if (parameter.Value is not DateTime value)
            return Parameter(storeType == "timestamptz" ? NpgsqlDbType.TimestampTz : NpgsqlDbType.Timestamp, null);

        if (storeType == "timestamptz")
            return value.Kind switch
            {
                DateTimeKind.Utc => Parameter(NpgsqlDbType.TimestampTz, value),
                DateTimeKind.Local => Parameter(NpgsqlDbType.TimestampTz, value.ToUniversalTime()),
                _ => throw AmbiguousDateTime(column!),
            };

        if (storeType == "timestamp")
            return value.Kind switch
            {
                DateTimeKind.Utc => Parameter(NpgsqlDbType.Timestamp, DateTime.SpecifyKind(value, DateTimeKind.Unspecified)),
                DateTimeKind.Local => Parameter(
                    NpgsqlDbType.Timestamp, DateTime.SpecifyKind(value.ToUniversalTime(), DateTimeKind.Unspecified)),
                _ => Parameter(NpgsqlDbType.Timestamp, value),
            };

        if (column is not null)
            return value.Kind switch
            {
                DateTimeKind.Utc => Parameter(NpgsqlDbType.TimestampTz, value),
                DateTimeKind.Local => Parameter(NpgsqlDbType.TimestampTz, value.ToUniversalTime()),
                _ => throw AmbiguousDateTime(column),
            };

        return value.Kind switch
        {
            DateTimeKind.Utc => Parameter(NpgsqlDbType.TimestampTz, value),
            DateTimeKind.Local => Parameter(NpgsqlDbType.TimestampTz, value.ToUniversalTime()),
            _ => Parameter(NpgsqlDbType.Timestamp, value),
        };
    }

    private static InvalidOperationException AmbiguousDateTime(Column column) =>
        new($"Cannot bind a DateTime with Kind=Unspecified to column '{column.Name}', "
            + (column.StoreType is null
                ? "whose PostgreSQL type is unknown: it could be timestamp or timestamptz."
                : $"whose PostgreSQL type is {column.StoreType}.")
            + " Pass a DateTime with Kind=Utc so the value names an instant.");

    /// <summary>The declared type without modifiers: <c>timestamp(3)</c> is <c>timestamp</c>.</summary>
    private static string? NormalizeStoreType(string? storeType)
    {
        if (storeType is null)
            return null;

        return storeType.Split('(')[0].Trim().ToLowerInvariant() switch
        {
            "timestamp with time zone" => "timestamptz",
            "timestamp without time zone" => "timestamp",
            var name => name,
        };
    }
}

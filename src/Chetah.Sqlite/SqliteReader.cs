using System.Collections;
using System.Data.Common;

namespace Chetah.Sqlite;

/// <summary>
/// Normalizes what the generated mappers read. Everything else — Guid and decimal from TEXT, bool from
/// INTEGER, DateTime parsing — the driver already does correctly; the one gap is DateTime Kind: a column declared
/// <c>timestamptz</c> holds an instant stored in UTC, so it reads back as Kind=Utc (as PostgreSQL does), while
/// <c>timestamp</c> and anything undeclared keep the driver's Unspecified. Only <see cref="DbDataReader"/> APIs are
/// used, so any ADO.NET SQLite driver works.
/// </summary>
internal sealed class SqliteReader(DbDataReader inner) : DbDataReader
{
    private bool?[]? _instant;

    private bool IsInstant(int ordinal)
    {
        _instant ??= new bool?[inner.FieldCount];
        return _instant[ordinal] ??= IsInstantType(inner.GetDataTypeName(ordinal));
    }

    private static bool IsInstantType(string? declaredType)
    {
        var name = declaredType?.Split('(')[0].Trim();
        return string.Equals(name, "timestamptz", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "timestamp with time zone", StringComparison.OrdinalIgnoreCase);
    }

    public override DateTime GetDateTime(int ordinal)
    {
        var value = inner.GetDateTime(ordinal);
        if (!IsInstant(ordinal))
            return value;

        return value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
    }

    public override T GetFieldValue<T>(int ordinal) =>
        typeof(T) == typeof(DateTime) ? (T)(object)GetDateTime(ordinal) : inner.GetFieldValue<T>(ordinal);

    public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) =>
        Task.FromResult(GetFieldValue<T>(ordinal));

    public override object this[int ordinal] => GetValue(ordinal);

    public override object this[string name] => GetValue(GetOrdinal(name));

    public override int Depth => inner.Depth;

    public override int FieldCount => inner.FieldCount;

    public override bool HasRows => inner.HasRows;

    public override bool IsClosed => inner.IsClosed;

    public override int RecordsAffected => inner.RecordsAffected;

    public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);

    public override byte GetByte(int ordinal) => inner.GetByte(ordinal);

    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) =>
        inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);

    public override char GetChar(int ordinal) => inner.GetChar(ordinal);

    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) =>
        inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);

    public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);

    public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);

    public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);

    public override IEnumerator GetEnumerator() => inner.GetEnumerator();

    public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);

    public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);

    public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);

    public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);

    public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);

    public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);

    public override string GetName(int ordinal) => inner.GetName(ordinal);

    public override int GetOrdinal(string name) => inner.GetOrdinal(name);

    public override string GetString(int ordinal) => inner.GetString(ordinal);

    public override object GetValue(int ordinal) => inner.GetValue(ordinal);

    public override int GetValues(object[] values) => inner.GetValues(values);

    public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);

    public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) =>
        inner.IsDBNullAsync(ordinal, cancellationToken);

    public override bool NextResult() => inner.NextResult();

    public override Task<bool> NextResultAsync(CancellationToken cancellationToken) =>
        inner.NextResultAsync(cancellationToken);

    public override bool Read() => inner.Read();

    public override Task<bool> ReadAsync(CancellationToken cancellationToken) => inner.ReadAsync(cancellationToken);

    public override void Close() => inner.Close();

    public override Task CloseAsync() => inner.CloseAsync();

    public override ValueTask DisposeAsync() => inner.DisposeAsync();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inner.Dispose();
    }
}

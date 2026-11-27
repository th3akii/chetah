using System.Data;
using Chetah.Sqlite;

namespace Chetah.Sqlite.Tests.Runtime;

/// <summary>Parameter binding: the storage conventions, decided before any connection exists.</summary>
public class SqliteProviderTests
{
    private static readonly SqliteProvider Provider = new("Data Source=/nonexistent/never-opened.db");

    private static (object? Value, DbType Type) Bind(object? value, Type clrType, Column? column = null)
    {
        var parameter = Assert.Single(Provider.ResolveParameters(
            new CompiledQuery("", [new CompiledParameter(value, clrType) { TargetColumn = column }])));
        return (parameter.Value, parameter.DbType);
    }

    private static Column Instant => new Column<DateTime>("taken") { StoreType = "timestamptz" };

    private static Column Wall => new Column<DateTime>("created") { StoreType = "timestamp(3)" };

    [Fact]
    public void Parameters_are_numbered_in_order_and_use_only_integer_and_text()
    {
        var resolved = Provider.ResolveParameters(new CompiledQuery("", [
            new CompiledParameter(1, typeof(int)),
            new CompiledParameter("x", typeof(string)),
            new CompiledParameter(null, typeof(long?)),
        ]));

        Assert.Equal(["$p1", "$p2", "$p3"], resolved.Select(p => p.ParameterName));
        Assert.Equal([DbType.Int64, DbType.String, DbType.Int64], resolved.Select(p => p.DbType));
        Assert.Equal(DBNull.Value, resolved[2].Value);
    }

    [Fact]
    public void Scalars_follow_the_storage_conventions()
    {
        Assert.Equal((1L, DbType.Int64), Bind(true, typeof(bool)));
        Assert.Equal((0L, DbType.Int64), Bind(false, typeof(bool?)));
        Assert.Equal((7L, DbType.Int64), Bind(7, typeof(int)));
        Assert.Equal((long.MinValue, DbType.Int64), Bind(long.MinValue, typeof(long)));
        Assert.Equal(("text", DbType.String), Bind("text", typeof(string)));
        Assert.Equal(("a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11", DbType.String),
            Bind(Guid.Parse("A0EEBC99-9C0B-4EF8-BB6D-6BB9BD380A11"), typeof(Guid)));
        Assert.Equal((DBNull.Value, DbType.String), Bind(null, typeof(Guid?)));
    }

    [Theory]
    [InlineData("12345678901234567.89", "12345678901234567.89")]
    [InlineData("12.50", "12.5")]
    [InlineData("100.00", "100")]
    [InlineData("0.00", "0")]
    [InlineData("-0.0000001", "-0.0000001")]
    [InlineData("79228162514264337593543950335", "79228162514264337593543950335")]
    public void Decimals_are_canonical_invariant_text(string value, string expected) =>
        Assert.Equal((expected, DbType.String), Bind(decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture), typeof(decimal)));

    [Fact]
    public void Unsupported_parameter_types_are_refused()
    {
        Assert.Throws<NotSupportedException>(() => Bind(1.5, typeof(double)));
        Assert.Throws<NotSupportedException>(() => Bind(null, typeof(byte[])));
    }

    [Fact]
    public void Timestamptz_stores_the_utc_instant()
    {
        var utc = new DateTime(2026, 1, 2, 3, 4, 5, 678, DateTimeKind.Utc).AddTicks(9);
        var local = DateTime.SpecifyKind(utc.ToLocalTime(), DateTimeKind.Local);

        Assert.Equal(("2026-01-02 03:04:05.6780009", DbType.String), Bind(utc, typeof(DateTime), Instant));
        Assert.Equal("2026-01-02 03:04:05.6780009", Bind(local, typeof(DateTime), Instant).Value);
        Assert.Equal("2026-01-02 03:04:05", Bind(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), typeof(DateTime), Instant).Value);
        var error = Assert.Throws<InvalidOperationException>(
            () => Bind(DateTime.SpecifyKind(utc, DateTimeKind.Unspecified), typeof(DateTime), Instant));
        Assert.Contains("taken", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Timestamp_stores_a_wall_clock()
    {
        var wall = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);

        Assert.Equal("2026-01-02 03:04:05", Bind(wall, typeof(DateTime), Wall).Value);
        Assert.Equal("2026-01-02 03:04:05", Bind(DateTime.SpecifyKind(wall, DateTimeKind.Utc), typeof(DateTime), Wall).Value);
        var local = DateTime.SpecifyKind(wall, DateTimeKind.Local);
        Assert.Equal(local.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss"), Bind(local, typeof(DateTime), Wall).Value);
    }

    [Fact]
    public void Datetime_for_a_column_of_unknown_type_must_name_an_instant()
    {
        var unknown = new Column<DateTime>("x");
        var wall = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);

        Assert.Equal("2026-01-02 03:04:05", Bind(DateTime.SpecifyKind(wall, DateTimeKind.Utc), typeof(DateTime), unknown).Value);
        var error = Assert.Throws<InvalidOperationException>(() => Bind(wall, typeof(DateTime), unknown));
        Assert.Contains("unknown", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Datetime_tied_to_no_column_is_never_refused()
    {
        var wall = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);

        Assert.Equal("2026-01-02 03:04:05", Bind(wall, typeof(DateTime)).Value);
        Assert.Equal((DBNull.Value, DbType.String), Bind(null, typeof(DateTime?), Instant));
    }

    [Fact]
    public void Store_type_names_are_matched_without_modifiers_or_spelling()
    {
        var spelledOut = new Column<DateTime>("t") { StoreType = "timestamp with time zone" };
        var wall = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified);

        Assert.Throws<InvalidOperationException>(() => Bind(wall, typeof(DateTime), spelledOut));
        Assert.Throws<InvalidOperationException>(
            () => Bind(wall, typeof(DateTime), new Column<DateTime>("t") { StoreType = "TIMESTAMPTZ(6)" }));
        Assert.Equal("2026-01-02 03:04:05", Bind(wall, typeof(DateTime), new Column<DateTime>("t") { StoreType = "timestamp without time zone" }).Value);
    }
}

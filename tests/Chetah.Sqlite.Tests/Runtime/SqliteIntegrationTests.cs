using Chetah.Tests.Generated;
using Chetah.Sqlite;
using Microsoft.Data.Sqlite;

namespace Chetah.Sqlite.Tests.Runtime;

/// <summary>
/// The generated bindings of the PostgreSQL tests, run against real SQLite databases: a temp file, a named
/// shared in-memory database and a file that existed before Chetah opened it.
/// </summary>
public class SqliteIntegrationTests
{
    public static TheoryData<DbKind> Kinds => new() { DbKind.TempFile, DbKind.SharedMemory, DbKind.ExistingFile };

    // ---------- CRUD ----------

    [Theory, MemberData(nameof(Kinds))]
    public async Task Select_insert_update_delete(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var db = database.Db;

        Assert.Equal(new[] { "Ada", "Ada", "Grace", "Linus" }, await db.Select<Stage2User>().OrderBy(u => u.Name).ThenBy(u => u.Id).Select(u => u.Name).ToListAsync());
        Assert.Equal(new Stage2User(2, "Grace", 45), await db.Select<Stage2User>().Where(u => u.Id == 2).SingleAsync());

        Assert.Equal(1, await db.Insert<Stage2User>().Values(new Stage2User(5, "Edsger", 72)).ExecuteAsync());
        Assert.Equal(2, await db.Insert<Stage2User>().Values(new Stage2User(6, "Barbara", 80), new Stage2User(7, "Donald", null)).ExecuteAsync());
        Assert.Equal(7, await db.Select<Stage2User>().CountAsync());

        Assert.Equal(1, await db.Update<Stage2User>().Set(u => u.Age, 73).Where(u => u.Id == 5).ExecuteAsync());
        Assert.Equal(73, (await db.Select<Stage2User>().Where(u => u.Id == 5).SingleAsync()).Age);
        Assert.Equal(2, await db.Update<Stage2User>().Set(u => u.Age, u => (u.Age ?? 0) + 1).Where(u => u.Id == 1 || u.Id == 7).ExecuteAsync());
        Assert.Equal(new[] { 37, 1 }, await db.Select<Stage2User>().Where(u => u.Id == 1 || u.Id == 7).OrderBy(u => u.Id).Select(u => u.Age!.Value).ToListAsync());

        Assert.Equal(3, await db.Delete<Stage2User>().Where(u => u.Id >= 5).ExecuteAsync());
        Assert.Equal(4, await db.Select<Stage2User>().CountAsync());
        Assert.Equal(0, await db.Delete<Stage2User>().Where(u => u.Id == 99).ExecuteAsync());
    }

    [Fact]
    public async Task Insert_with_defaults_and_generated_column()
    {
        await using var database = await TestDatabase.CreateAsync(DbKind.TempFile);
        var db = database.Db;

        // Id, Nickname and Status are DEFAULT: the columns are omitted and SQLite applies its own defaults.
        var student = await db.Insert<Student>()
            .Values(new { Id = DefaultValue.Value, FirstName = "Ada", Nickname = DefaultValue.Value, Status = DefaultValue.Value })
            .ReturningAll().SingleAsync();

        Assert.Equal(new Student(1, "Ada", null, "none", "new", "Ada (new)"), student);
        Assert.Equal(1, (await db.Insert<Note>().DefaultValues().Returning(n => n.Id).SingleAsync()));
        Assert.Equal(2, (await db.Insert<Note>().Values(new { Id = DefaultValue.Value, Body = "x" }).Returning(n => n.Id).SingleAsync()));
        Assert.Equal(1, await db.Insert<AlwaysNote>().Values(new { Id = DefaultValue.Value, Body = "y" }).ExecuteAsync());
        Assert.Contains("generated", (await Assert.ThrowsAsync<InvalidOperationException>(() => db.Insert<Student>()
            .Values(new { FirstName = "Bo", Display = "x" }).ExecuteAsync())).Message);
    }

    // ---------- RETURNING / upsert ----------

    [Theory, MemberData(nameof(Kinds))]
    public async Task Returning_from_insert_update_and_delete(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var db = database.Db;

        var inserted = await db.Insert<Stage2User>().Values(new Stage2User(5, "Edsger", 72)).Returning(u => new { u.Id, u.Name }).SingleAsync();
        Assert.Equal((5, "Edsger"), (inserted.Id, inserted.Name));

        var updated = await db.Update<Stage2User>().Set(u => u.Age, 73).Where(u => u.Id == 5).ReturningAll().ToListAsync();
        Assert.Equal(new Stage2User(5, "Edsger", 73), Assert.Single(updated));

        var deleted = await db.Delete<Stage2User>().Where(u => u.Id == 5).Returning(u => u.Name).ToListAsync();
        Assert.Equal("Edsger", Assert.Single(deleted));
        Assert.Empty(await db.Delete<Stage2User>().Where(u => u.Id == 5).ReturningAll().ToListAsync());
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Upsert_do_update_and_do_nothing(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var db = database.Db;

        await db.Insert<Stage2User>().Values(new Stage2User(1, "Ada Lovelace", 99))
            .OnConflict(u => u.Id).DoUpdate(update => update.SetExcluded(u => u.Name).Set(u => u.Age, 40))
            .ExecuteAsync();
        Assert.Equal(new Stage2User(1, "Ada Lovelace", 40), await db.Select<Stage2User>().Where(u => u.Id == 1).SingleAsync());

        Assert.Equal(0, await db.Insert<Stage2User>().Values(new Stage2User(1, "Other", 1)).OnConflict(u => u.Id).DoNothing().ExecuteAsync());
        Assert.Equal(0, await db.Insert<Stage2User>().Values(new Stage2User(2, "Other", 1)).OnConflictDoNothing().ExecuteAsync());
        Assert.Equal("Grace", (await db.Select<Stage2User>().Where(u => u.Id == 2).SingleAsync()).Name);

        var fresh = await db.Insert<Stage2User>().Values(new Stage2User(9, "New", null))
            .OnConflict(u => u.Id).DoUpdate(update => update.SetExcluded(u => u.Name))
            .Returning(u => u.Name).SingleAsync();
        Assert.Equal("New", fresh);
    }

    // ---------- joins ----------

    [Theory, MemberData(nameof(Kinds))]
    public async Task Inner_and_left_joins_with_presence(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var users = database.Db.Select<Stage2User>();

        var inner = await users.InnerJoin<Stage2Order>((u, o) => u.Id == o.UserId).OrderBy(r => r.Right.Id)
            .Select(r => new { UserId = r.Left.Id, OrderId = r.Right.Id }).ToListAsync();
        Assert.Equal(new[] { (1, 10), (1, 11), (2, 12), (2, 13) }, inner.Select(r => (r.UserId, r.OrderId)));

        var left = users.LeftJoin<Stage2Order>((u, o) => u.Id == o.UserId);
        var pairs = await left.OrderBy(r => r.Left.Id).ThenBy(r => r.Right == null ? (int?)null : r.Right.Id)
            .Select(r => new { UserId = r.Left.Id, OrderId = r.Right == null ? (int?)null : r.Right.Id }).ToListAsync();
        Assert.Equal(new[] { (1, (int?)10), (1, 11), (2, 12), (2, 13), (3, null), (4, null) }, pairs.Select(r => (r.UserId, r.OrderId)));

        var withoutOrders = await left.Where(r => r.Right == null).OrderBy(r => r.Left.Id).ToListAsync();
        Assert.Equal(new[] { 3, 4 }, withoutOrders.Select(r => r.Left.Id));
        Assert.All(withoutOrders, r => Assert.Null(r.Right));
        var withOrders = await left.Where(r => r.Right != null).ToListAsync();
        Assert.Equal(4, withOrders.Count);
        Assert.All(withOrders, r => Assert.NotNull(r.Right));
    }

    [Fact]
    public async Task Update_from_and_delete_with_joins()
    {
        await using var database = await TestDatabase.CreateAsync(DbKind.TempFile);
        var db = database.Db;

        var updated = await db.Update<Stage2Order>().InnerJoin<Stage2User>((o, u) => u.Id == o.UserId)
            .Set(r => r.Left.Note, r => r.Right.Name).Where(r => r.Right.Age > 40).ExecuteAsync();
        Assert.Equal(2, updated);
        Assert.Equal(new[] { "Grace", "Grace" }, await db.Select<Stage2Order>().Where(o => o.UserId == 2).Select(o => o.Note!).ToListAsync());

        var deleted = await db.Delete<Stage2Order>().InnerJoin<Stage2User>((o, u) => u.Id == o.UserId)
            .Where(r => r.Right.Age > 40).ExecuteAsync();
        Assert.Equal(2, deleted);
        Assert.Equal(new[] { 10, 11 }, await db.Select<Stage2Order>().OrderBy(o => o.Id).Select(o => o.Id).ToListAsync());
    }

    [Fact]
    public async Task Update_from_returning_reads_only_the_target_and_refuses_joined_columns()
    {
        await using var database = await TestDatabase.CreateAsync(DbKind.TempFile);
        var db = database.Db;

        var returned = await db.Update<Stage2Order>().InnerJoin<Stage2User>((o, u) => u.Id == o.UserId)
            .Set(r => r.Left.Note, "again").Where(r => r.Right.Name == "Grace")
            .Returning(r => new { r.Left.Id, r.Left.Note }).ToListAsync();
        Assert.Equal(new[] { (12, "again"), (13, "again") }, returned.Select(r => (r.Id, r.Note!)).OrderBy(r => r.Item1));

        await Assert.ThrowsAsync<NotSupportedException>(() => db.Update<Stage2Order>().InnerJoin<Stage2User>((o, u) => u.Id == o.UserId)
            .Set(r => r.Left.Note, "again").Where(r => r.Right.Name == "Grace").Returning(r => r.Right.Name).ToListAsync());
    }

    [Fact]
    public async Task Joined_delete_removes_a_target_row_once_however_many_sources_match()
    {
        await using var database = await TestDatabase.CreateAsync(DbKind.TempFile);
        await using var lax = new SqliteDb(database.ConnectionString + ";Foreign Keys=False", TestDatabase.Bindings);

        // Three order rows match, but Ada (two of them) and Grace (one) are each deleted once.
        var deleted = await lax.Delete<Stage2User>().InnerJoin<Stage2Order>((u, o) => o.UserId == u.Id)
            .Where(r => r.Right.Amount >= 10).ExecuteAsync();

        Assert.Equal(2, deleted);
        Assert.Equal(new[] { 3, 4 }, await lax.Select<Stage2User>().OrderBy(u => u.Id).Select(u => u.Id).ToListAsync());
    }

    [Fact]
    public async Task Delete_with_join_returning_target_columns()
    {
        await using var database = await TestDatabase.CreateAsync(DbKind.TempFile);
        var db = database.Db;

        var rows = await db.Delete<Stage2Order>().InnerJoin<Stage2User>((o, u) => u.Id == o.UserId)
            .Where(r => r.Right.Name == "Grace").Returning(r => new { r.Left.Id, r.Left.Amount }).ToListAsync();

        Assert.Equal(new[] { (12, 5), (13, 15) }, rows.Select(r => (r.Id, r.Amount)).OrderBy(r => r.Item1));
        await Assert.ThrowsAsync<NotSupportedException>(() => db.Delete<Stage2Order>().InnerJoin<Stage2User>((o, u) => u.Id == o.UserId)
            .Where(r => r.Right.Name == "Ada").Returning(r => r.Right.Name).ToListAsync());
    }

    // ---------- grouping / aggregates ----------

    [Theory, MemberData(nameof(Kinds))]
    public async Task GroupBy_having_and_aggregates(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var orders = database.Db.Select<Stage2Order>();

        var totals = await orders.GroupBy(o => o.UserId).Having(o => Sql.Sum(o.Amount) >= 25)
            .Select(o => new { o.UserId, Count = Sql.Count(), Notes = Sql.Count(o.Note), Total = Sql.Sum(o.Amount), Mean = Sql.Average(o.Amount), Min = Sql.Min(o.Amount), Max = Sql.Max(o.Note) })
            .OrderBy(r => r.UserId).ToListAsync();

        var row = Assert.Single(totals);
        Assert.Equal((1, 2L, 1L, (long?)30, 15m, 10, "alpha"), (row.UserId, row.Count, row.Notes, row.Total, row.Mean, row.Min, row.Max));

        var all = await orders.GroupBy(o => o.UserId).Select(o => new { o.UserId, Total = Sql.Sum(o.Amount), Mean = Sql.Average(o.Amount) })
            .OrderBy(r => r.UserId).ToListAsync();
        Assert.Equal(new[] { (1, (long?)30, (decimal?)15m), (2, 20L, 10m) }, all.Select(r => (r.UserId, r.Total, r.Mean)));

        var empty = await orders.Where(o => o.Id == -1).GroupBy(o => o.UserId).Select(o => new { Total = Sql.Sum(o.Amount) }).ToListAsync();
        Assert.Empty(empty);
    }

    [Fact]
    public async Task Sum_and_average_of_long_read_as_decimal()
    {
        await using var database = await TestDatabase.CreateAsync(DbKind.TempFile);
        var db = database.Db;
        var token = Guid.NewGuid();
        var at = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Unspecified);
        await db.Insert<TestWidgets>().Values(
            new TestWidgets(1, "a", 4_000_000_000, true, token, at),
            new TestWidgets(2, null, 5_000_000_001, true, null, at)).ExecuteAsync();

        var stats = await db.Select<TestWidgets>().GroupBy(w => w.Active)
            .Select(w => new { Total = Sql.Sum(w.Quantity), Mean = Sql.Average(w.Quantity), Labels = Sql.Count(w.Label) }).SingleAsync();

        Assert.Equal(9_000_000_001m, stats.Total);
        Assert.Equal(4_500_000_000.5m, stats.Mean);
        Assert.Equal(1L, stats.Labels);
        Assert.Equal(2L, await db.Select<TestWidgets>().Where(w => w.Quantity > 1).CountAsync());
        Assert.Equal(1L, await db.Select<TestWidgets>().Where(w => w.Active).Select(w => w.Label).Distinct().Where(l => l != null).CountAsync());
    }

    // ---------- NULL semantics ----------

    [Theory, MemberData(nameof(Kinds))]
    public async Task Null_comparisons_follow_the_clr(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var users = database.Db.Select<Stage2User>();
        async Task<int[]> Ids(TypedSelectQuery<Stage2User> query) => (await query.OrderBy(u => u.Id).Select(u => u.Id).ToListAsync()).ToArray();

        Assert.Equal(new[] { 3 }, await Ids(users.Where(u => u.Age == null)));
        Assert.Equal(new[] { 1, 2, 4 }, await Ids(users.Where(u => u.Age != null)));
        int? wanted = 36;
        int? none = null;
        Assert.Equal(new[] { 1 }, await Ids(users.Where(u => u.Age == wanted)));
        Assert.Equal(new[] { 2, 3, 4 }, await Ids(users.Where(u => u.Age != wanted)));
        Assert.Equal(new[] { 3 }, await Ids(users.Where(u => u.Age == none)));
        Assert.Equal(new[] { 1, 2, 4 }, await Ids(users.Where(u => u.Age != none)));
        // A comparison with a NULL age is false, and so is its negation's null leg: !(NULL >= 18) is true in C#.
        Assert.Equal(new[] { 1, 2 }, await Ids(users.Where(u => u.Age >= 18)));
        Assert.Equal(new[] { 3, 4 }, await Ids(users.Where(u => !(u.Age >= 18))));
        int?[] ages = [null, 36];
        Assert.Equal(new[] { 1, 3 }, await Ids(users.Where(u => ages.Contains(u.Age))));
        Assert.Equal(new[] { 2, 4 }, await Ids(users.Where(u => !ages.Contains(u.Age))));
        Assert.Equal(new[] { 1, 2, 3, 4 }, await Ids(users.Where(u => u.Name != null)));
        Assert.Equal(new[] { 1, 3 }, await Ids(users.Where(u => u.Age == null || u.Age == 36)));
    }

    // ---------- strings: LIKE ----------

    [Theory, MemberData(nameof(Kinds))]
    public async Task Like_is_case_sensitive_and_literal(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var orders = database.Db.Select<Stage2Order>();
        async Task<int[]> Ids(TypedSelectQuery<Stage2Order> query) => (await query.OrderBy(o => o.Id).Select(o => o.Id).ToListAsync()).ToArray();

        // SQLite's own LIKE would match 'alpha' and 'Alpha' both ways.
        Assert.Equal(new[] { 10 }, await Ids(orders.Where(o => o.Note!.Contains("alp"))));
        Assert.Equal(new[] { 13 }, await Ids(orders.Where(o => o.Note!.Contains("Alp"))));
        Assert.Equal(new[] { 10 }, await Ids(orders.Where(o => o.Note!.StartsWith("al"))));
        Assert.Equal(new[] { 13 }, await Ids(orders.Where(o => o.Note!.EndsWith("Alpha"))));
        Assert.Equal(new[] { 10, 13 }, await Ids(orders.Where(o => o.Note!.EndsWith("pha"))));
        Assert.Equal(new[] { 10, 12, 13 }, await Ids(orders.Where(o => o.Note!.EndsWith(""))));
        Assert.Equal(new[] { 10, 12, 13 }, await Ids(orders.Where(o => o.Note!.Contains(""))));
        // Wildcards of the user's text are plain characters.
        Assert.Equal(new[] { 12 }, await Ids(orders.Where(o => o.Note!.Contains("%_"))));
        Assert.Equal(new[] { 12 }, await Ids(orders.Where(o => o.Note!.StartsWith("b%"))));
        Assert.Empty(await Ids(orders.Where(o => o.Note!.Contains("a_p"))));
        Assert.Empty(await Ids(orders.Where(o => o.Note!.Contains("ALPHA"))));
        // A NULL note is not a match for the negation either, as in C#'s null-conditional world.
        Assert.Equal(new[] { 11 }, await Ids(orders.Where(o => !o.Note!.Contains("a") && o.Note == null)));
        Assert.Equal(new[] { 11, 12 }, await Ids(orders.Where(o => !o.Note!.Contains("a"))));
    }

    // ---------- limit / offset / distinct / order ----------

    [Theory, MemberData(nameof(Kinds))]
    public async Task Limit_offset_distinct_and_ordering(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var users = database.Db.Select<Stage2User>();

        Assert.Equal(new[] { 1, 2 }, await users.OrderBy(u => u.Id).Limit(2).Select(u => u.Id).ToListAsync());
        Assert.Equal(new[] { 2, 3, 4 }, await users.OrderBy(u => u.Id).Offset(1).Select(u => u.Id).ToListAsync());
        Assert.Equal(new[] { 2, 3 }, await users.OrderBy(u => u.Id).Offset(1).Limit(2).Select(u => u.Id).ToListAsync());
        Assert.Empty(await users.Limit(0).ToListAsync());
        Assert.Equal(new[] { "Ada", "Grace", "Linus" }, await users.Select(u => u.Name).Distinct().OrderBy(n => n).ToListAsync());
        // NULL ages sort like PostgreSQL: last ascending, first descending.
        Assert.Equal(new[] { 4, 1, 2, 3 }, await users.OrderBy(u => u.Age).Select(u => u.Id).ToListAsync());
        Assert.Equal(new[] { 3, 2, 1, 4 }, await users.OrderByDescending(u => u.Age).Select(u => u.Id).ToListAsync());
        Assert.Equal(2L, await users.Limit(2).CountAsync());
        Assert.Equal(3L, await users.Select(u => u.Name).Distinct().CountAsync());
        Assert.True(await users.Where(u => u.Id == 1).AnyAsync());
        Assert.False(await users.Where(u => u.Id == 99).AnyAsync());
        Assert.Null(await users.Where(u => u.Id == 99).FirstOrDefaultAsync());
    }

    // ---------- type round trips ----------

    [Theory, MemberData(nameof(Kinds))]
    public async Task Scalar_types_round_trip_through_the_generated_binding(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var db = database.Db;
        var token = Guid.Parse("A0EEBC99-9C0B-4EF8-BB6D-6BB9BD380A11");
        var wall = new DateTime(2026, 3, 4, 5, 6, 7, 123, DateTimeKind.Unspecified).AddTicks(4567);

        await db.Insert<TestWidgets>().Values(
            new TestWidgets(1, "héllo \"quoted\" 'single'", long.MaxValue, true, token, wall),
            new TestWidgets(2, null, long.MinValue, false, null, DateTime.SpecifyKind(wall, DateTimeKind.Utc)),
            new TestWidgets(3, "", 0, true, Guid.Empty, wall.AddYears(-2000))).ExecuteAsync();

        var rows = await db.Select<TestWidgets>().OrderBy(w => w.Id).ToListAsync();
        Assert.Equal(new TestWidgets(1, "héllo \"quoted\" 'single'", long.MaxValue, true, token, wall), rows[0]);
        Assert.Equal(DateTimeKind.Unspecified, rows[0].Created.Kind);
        // A Utc value in a `timestamp` column keeps its UTC wall clock.
        Assert.Equal(new TestWidgets(2, null, long.MinValue, false, null, wall), rows[1]);
        Assert.Equal(new TestWidgets(3, "", 0, true, Guid.Empty, wall.AddYears(-2000)), rows[2]);

        // The stored forms are the documented storage conventions.
        Assert.Equal("a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11", await database.ScalarAsync("SELECT token FROM test_widgets WHERE id = 1"));
        Assert.Equal("text", await database.ScalarAsync("SELECT typeof(token) FROM test_widgets WHERE id = 1"));
        Assert.Equal("2026-03-04 05:06:07.1234567", await database.ScalarAsync("SELECT created FROM test_widgets WHERE id = 1"));
        Assert.Equal(1L, await database.ScalarAsync("SELECT active FROM test_widgets WHERE id = 1"));
        Assert.Equal("integer", await database.ScalarAsync("SELECT typeof(active) FROM test_widgets WHERE id = 1"));

        // Filtering by every type.
        Assert.Equal(1, (await db.Select<TestWidgets>().Where(w => w.Token == token).SingleAsync()).Id);
        Assert.Equal(1, (await db.Select<TestWidgets>().Where(w => w.Created == wall && w.Active).OrderBy(w => w.Id).FirstAsync()).Id);
        var longAgo = wall.AddYears(-1);
        Assert.Equal(new[] { 3 }, await db.Select<TestWidgets>().Where(w => w.Created < longAgo).Select(w => w.Id).ToListAsync());
        Assert.Equal(new[] { 1, 2 }, await db.Select<TestWidgets>().Where(w => w.Created >= wall).OrderBy(w => w.Id).Select(w => w.Id).ToListAsync());
        Assert.Equal(new[] { 1 }, await db.Select<TestWidgets>().Where(w => w.Quantity == long.MaxValue).Select(w => w.Id).ToListAsync());
    }

    [Theory, MemberData(nameof(Kinds))]
    public async Task Decimal_keeps_full_precision_and_supports_equality(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var db = database.Db;
        var taken = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        var precise = 12345678901234567.89m;

        await db.Insert<Measurement>().Values(
            new Measurement(1, precise, taken, "precise"),
            new Measurement(2, 12.50m, taken, null),
            new Measurement(3, -0.0000001m, taken, null),
            new Measurement(4, 79228162514264337593543950335m, taken, null)).ExecuteAsync();

        var rows = await db.Select<Measurement>().OrderBy(m => m.Id).ToListAsync();
        Assert.Equal(new[] { precise, 12.5m, -0.0000001m, 79228162514264337593543950335m }, rows.Select(m => m.Price));
        Assert.Equal("12345678901234567.89", await database.ScalarAsync("SELECT price FROM measurements WHERE id = 1"));
        Assert.Equal("text", await database.ScalarAsync("SELECT typeof(price) FROM measurements WHERE id = 1"));
        // 12.50 and 12.5 are one value, hence one canonical text.
        Assert.Equal("12.5", await database.ScalarAsync("SELECT price FROM measurements WHERE id = 2"));

        Assert.Equal(new[] { 1 }, await db.Select<Measurement>().Where(m => m.Price == precise).Select(m => m.Id).ToListAsync());
        Assert.Equal(new[] { 2 }, await db.Select<Measurement>().Where(m => m.Price == 12.500m).Select(m => m.Id).ToListAsync());
        Assert.Equal(new[] { 1, 3, 4 }, await db.Select<Measurement>().Where(m => m.Price != 12.5m).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync());
        decimal[] wanted = [12.5m, -0.0000001m];
        Assert.Equal(new[] { 2, 3 }, await db.Select<Measurement>().Where(m => wanted.Contains(m.Price)).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync());
        Assert.Equal(new[] { 1 }, await db.Select<Measurement>().Where(m => m.Note != null).Select(m => m.Id).ToListAsync());
        Assert.Equal(1m, (await db.Update<Measurement>().Set(m => m.Price, 1.10m).Where(m => m.Id == 2).Returning(m => m.Price).SingleAsync()) - 0.1m);
    }

    [Fact]
    public async Task Timestamptz_reads_back_as_utc_and_timestamp_as_unspecified()
    {
        await using var database = await TestDatabase.CreateAsync(DbKind.TempFile);
        var db = database.Db;
        var instant = new DateTime(2026, 6, 1, 9, 30, 15, 250, DateTimeKind.Utc);
        var local = TimeZoneInfo.ConvertTimeFromUtc(instant, TimeZoneInfo.CreateCustomTimeZone("t", TimeSpan.FromHours(5), "t", "t"));

        await db.Insert<Measurement>().Values(
            new Measurement(1, 1m, instant, null),
            new Measurement(2, 2m, DateTime.SpecifyKind(instant.ToLocalTime(), DateTimeKind.Local), null)).ExecuteAsync();

        var rows = await db.Select<Measurement>().OrderBy(m => m.Id).ToListAsync();
        Assert.All(rows, m => Assert.Equal(DateTimeKind.Utc, m.Taken.Kind));
        Assert.All(rows, m => Assert.Equal(instant, m.Taken));
        Assert.NotEqual(DateTimeKind.Local, local.Kind);

        // Through a projection and a LEFT join the declared type is still known.
        var projected = await db.Select<Measurement>().Where(m => m.Id == 1).Select(m => m.Taken).SingleAsync();
        Assert.Equal(DateTimeKind.Utc, projected.Kind);
        var joined = await db.Select<Stage2User>().Where(u => u.Id == 1)
            .LeftJoin<Measurement>((u, m) => u.Id == m.Id).SingleAsync();
        Assert.Equal(DateTimeKind.Utc, joined.Right!.Taken.Kind);

        Assert.Equal(new[] { 1, 2 }, await db.Select<Measurement>().Where(m => m.Taken == instant).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync());
        var justBefore = instant.AddSeconds(-1);
        Assert.Equal(new[] { 1, 2 }, await db.Select<Measurement>().Where(m => m.Taken > justBefore).OrderBy(m => m.Id).Select(m => m.Id).ToListAsync());
        Assert.Empty(await db.Select<Measurement>().Where(m => m.Taken > instant).ToListAsync());
    }

    [Fact]
    public async Task Unspecified_datetime_for_timestamptz_is_refused_before_any_io()
    {
        // The database file can never open: the refusal must come from validation, not the driver.
        await using var db = new SqliteDb("Data Source=/nonexistent/never-opened.db", TestDatabase.Bindings);
        var unspecified = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Unspecified);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.Insert<Measurement>().Values(new Measurement(1, 1m, unspecified, null)).ExecuteAsync());
        Assert.Contains("taken", error.Message, StringComparison.Ordinal);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => db.Select<Measurement>().Where(m => m.Taken == unspecified).ToListAsync());
    }

    [Fact]
    public async Task Existing_database_written_by_raw_sql_is_read_correctly()
    {
        await using var database = await TestDatabase.CreateAsync(DbKind.ExistingFile);
        await database.ExecuteAsync("""
            INSERT INTO test_widgets (id, label, quantity, active, token, created)
                VALUES (1, 'raw', 5, 1, 'A0EEBC99-9C0B-4EF8-BB6D-6BB9BD380A11', '2026-03-04 05:06:07');
            INSERT INTO measurements (id, price, taken, note) VALUES (1, '12345678901234567.89', '2026-03-04 05:06:07.5', NULL);
            INSERT INTO students (first_name) VALUES ('Raw');
            """);
        var db = database.Db;

        var widget = await db.Select<TestWidgets>().SingleAsync();
        Assert.Equal(new TestWidgets(1, "raw", 5, true, Guid.Parse("a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11"), new DateTime(2026, 3, 4, 5, 6, 7)), widget);
        var measurement = await db.Select<Measurement>().SingleAsync();
        Assert.Equal(12345678901234567.89m, measurement.Price);
        Assert.Equal(new DateTime(2026, 3, 4, 5, 6, 7, 500, DateTimeKind.Utc), measurement.Taken);
        Assert.Equal("Raw (new)", (await db.Select<Student>().SingleAsync()).Display);
    }

    // ---------- foreign keys ----------

    [Theory, MemberData(nameof(Kinds))]
    public async Task Foreign_keys_are_enforced(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var db = database.Db;

        var insert = await Assert.ThrowsAsync<SqliteException>(
            () => db.Insert<Stage2Order>().Values(new Stage2Order(99, 12345, 1, null)).ExecuteAsync());
        Assert.Contains("FOREIGN KEY", insert.Message, StringComparison.OrdinalIgnoreCase);

        var delete = await Assert.ThrowsAsync<SqliteException>(() => db.Delete<Stage2User>().Where(u => u.Id == 1).ExecuteAsync());
        Assert.Contains("FOREIGN KEY", delete.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, await db.Select<Stage2User>().CountAsync());
    }

    [Fact]
    public async Task Foreign_keys_can_be_switched_off_explicitly()
    {
        await using var database = await TestDatabase.CreateAsync(DbKind.TempFile);
        await using var lax = new SqliteDb(database.ConnectionString + ";Foreign Keys=False", TestDatabase.Bindings);

        Assert.Equal(1, await lax.Insert<Stage2Order>().Values(new Stage2Order(99, 12345, 1, null)).ExecuteAsync());
    }

    // ---------- transactions ----------

    [Theory, MemberData(nameof(Kinds))]
    public async Task Transaction_commit_rollback_and_dispose(DbKind kind)
    {
        await using var database = await TestDatabase.CreateAsync(kind);
        var db = database.Db;

        await using (var committed = await db.BeginTransactionAsync())
        {
            await committed.Insert<Stage2User>().Values(new Stage2User(5, "Committed", null)).ExecuteAsync();
            Assert.Equal(5, await committed.Select<Stage2User>().CountAsync());
            await committed.CommitAsync();
        }
        Assert.Equal(5, await db.Select<Stage2User>().CountAsync());

        await using (var rolledBack = await db.BeginTransactionAsync())
        {
            await rolledBack.Insert<Stage2User>().Values(new Stage2User(6, "RolledBack", null)).ExecuteAsync();
            await rolledBack.Update<Stage2User>().Set(u => u.Name, "Changed").Where(u => u.Id == 1).ExecuteAsync();
            await rolledBack.RollbackAsync();
        }
        Assert.Equal(5, await db.Select<Stage2User>().CountAsync());
        Assert.Equal("Ada", (await db.Select<Stage2User>().Where(u => u.Id == 1).SingleAsync()).Name);

        await using (var abandoned = await db.BeginTransactionAsync())
        {
            await abandoned.Insert<Stage2User>().Values(new Stage2User(7, "Abandoned", null)).ExecuteAsync();
            await abandoned.Delete<Stage2User>().Where(u => u.Id == 5).ExecuteAsync();
        }
        Assert.Equal(5, await db.Select<Stage2User>().CountAsync());
        Assert.Empty(await db.Select<Stage2User>().Where(u => u.Id == 7).ToListAsync());
    }

    [Fact]
    public async Task Failed_statement_in_a_transaction_can_be_rolled_back()
    {
        await using var database = await TestDatabase.CreateAsync(DbKind.TempFile);
        var db = database.Db;

        await using var transaction = await db.BeginTransactionAsync();
        await transaction.Insert<Stage2User>().Values(new Stage2User(5, "Fine", null)).ExecuteAsync();
        await Assert.ThrowsAsync<SqliteException>(
            () => transaction.Insert<Stage2User>().Values(new Stage2User(5, "Duplicate", null)).ExecuteAsync());
        await transaction.RollbackAsync();

        Assert.Equal(4, await db.Select<Stage2User>().CountAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => transaction.BeginTransactionAsync());
    }

    // ---------- connections ----------

    [Fact]
    public async Task Shared_memory_database_lives_while_the_db_is_alive()
    {
        var connectionString = $"Data Source=chetah_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
        var db = new SqliteDb(connectionString, TestDatabase.Bindings);
        await using (var raw = new SqliteConnection(connectionString))
        {
            await raw.OpenAsync();
            await using var command = raw.CreateCommand();
            command.CommandText = "CREATE TABLE notes (id INTEGER PRIMARY KEY, body TEXT)";
            await command.ExecuteNonQueryAsync();
        }

        await db.Insert<Note>().Values(new Note(1, "kept")).ExecuteAsync();
        // Every statement opens a fresh connection and still sees the data.
        Assert.Equal("kept", Assert.Single(await db.Select<Note>().ToListAsync()).Body);
        await using (var second = new SqliteDb(connectionString, TestDatabase.Bindings))
            Assert.Equal(1, await second.Select<Note>().CountAsync());

        await db.DisposeAsync();
        await using var reopened = new SqliteDb(connectionString, TestDatabase.Bindings);
        await Assert.ThrowsAsync<SqliteException>(() => reopened.Select<Note>().ToListAsync());
    }

    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=:memory:;Mode=Memory;Cache=Shared")]
    [InlineData("Data Source=name;Mode=Memory")]
    [InlineData("Data Source=")]
    public void Private_in_memory_databases_are_refused(string connectionString)
    {
        var error = Assert.Throws<NotSupportedException>(() => new SqliteDb(connectionString));
        Assert.Contains("Cache=Shared", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Connections_come_from_a_replaceable_factory()
    {
        await using var database = await TestDatabase.CreateAsync(DbKind.TempFile);
        var opened = 0;
        var provider = new SqliteProvider(async cancellationToken =>
        {
            opened++;
            var connection = new SqliteConnection(database.ConnectionString + ";Foreign Keys=True");
            await connection.OpenAsync(cancellationToken);
            return connection;
        });

        var users = await new FactoryDb(provider).Select<Stage2User>().OrderBy(u => u.Id).ToListAsync();

        Assert.Equal(4, users.Count);
        Assert.Equal(1, opened);
    }

    private sealed class FactoryDb(SqliteProvider provider) : ChetahDb(provider, TestDatabase.Bindings);
}

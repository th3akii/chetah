using Chetah.Tests.Generated;
using Chetah.Sqlite;

namespace Chetah.Sqlite.Tests.Runtime;

/// <summary>SQL text of every supported operation and every refused construct. No database is opened.</summary>
public class SqliteCompilerTests
{
    private static readonly SqliteDb Db = new("Data Source=/nonexistent/never-opened.db", TestDatabase.Bindings);

    private static void AssertSql(string expected, CompiledQuery actual) => Assert.Equal(expected, actual.Sql);

    [Fact]
    public void Select_uses_named_parameters_and_quoted_identifiers()
    {
        var compiled = Db.Select<Stage2User>().Where(user => user.Id == 7 && user.Name == "Ada").Compile();

        AssertSql("SELECT \"t0\".\"id\", \"t0\".\"name\", \"t0\".\"age\" FROM \"users\" AS \"t0\" "
            + "WHERE (\"t0\".\"id\" = $p1) AND (\"t0\".\"name\" IS $p2)", compiled);
        Assert.Equal([7, "Ada"], compiled.Parameters.Select(p => p.Value));
    }

    [Fact]
    public void Quoting_doubles_embedded_quotes()
    {
        var table = new Table("we\"ird", new Column[] { new Column<int>("co\"l") { IsNullable = false } });
        var compiled = new SqliteSqlCompiler().Compile(new SelectQuery(table));

        AssertSql("SELECT \"t0\".\"co\"\"l\" FROM \"we\"\"ird\" AS \"t0\"", compiled);
    }

    [Fact]
    public void Null_comparisons_use_IS()
    {
        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"users\" AS \"t0\" WHERE \"t0\".\"age\" IS NULL",
            Db.Select<Stage2User>().Where(user => user.Age == null).Select(user => user.Id).Compile());
        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"users\" AS \"t0\" WHERE \"t0\".\"age\" IS NOT NULL",
            Db.Select<Stage2User>().Where(user => user.Age != null).Select(user => user.Id).Compile());
    }

    [Fact]
    public void Nullable_equality_is_null_safe_with_IS()
    {
        int? wanted = 36;
        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"users\" AS \"t0\" WHERE \"t0\".\"age\" IS $p1",
            Db.Select<Stage2User>().Where(user => user.Age == wanted).Select(user => user.Id).Compile());
        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"users\" AS \"t0\" WHERE \"t0\".\"age\" IS NOT $p1",
            Db.Select<Stage2User>().Where(user => user.Age != wanted).Select(user => user.Id).Compile());
    }

    [Theory]
    [InlineData(LikeMatchKind.Contains, "instr(\"t0\".\"name\", $p1) > 0")]
    [InlineData(LikeMatchKind.StartsWith, "substr(\"t0\".\"name\", 1, length($p1)) = $p1")]
    [InlineData(LikeMatchKind.EndsWith, "substr(\"t0\".\"name\", length(\"t0\".\"name\") - length($p1) + 1) = $p1")]
    public void Like_is_an_exact_case_sensitive_comparison_on_the_raw_text(LikeMatchKind kind, string predicate)
    {
        var table = Stage2User_Table();
        var query = new SelectQuery(table)
        {
            Predicate = new SqlLike(new SqlColumn(0, "name", typeof(string), false), "a%_\\", kind),
        };

        var compiled = new SqliteSqlCompiler().Compile(query);

        Assert.Contains($"WHERE {predicate}", compiled.Sql);
        Assert.DoesNotContain("LIKE", compiled.Sql);
        // The pattern is bound unescaped and without wildcards: instr/substr treat every character literally.
        Assert.Equal("a%_\\", Assert.Single(compiled.Parameters).Value);
    }

    [Fact]
    public void Like_on_a_nullable_column_stays_two_valued()
    {
        var compiled = Db.Select<Stage2Order>().Where(order => order.Note!.Contains("a")).Select(order => order.Id).Compile();

        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"orders\" AS \"t0\" WHERE (instr(\"t0\".\"note\", $p1) > 0) IS TRUE", compiled);
    }

    [Fact]
    public void Limit_and_offset()
    {
        var users = Db.Select<Stage2User>().Select(user => user.Id);

        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"users\" AS \"t0\" LIMIT $p1", users.Limit(5).Compile());
        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"users\" AS \"t0\" LIMIT -1 OFFSET $p1", users.Offset(2).Compile());
        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"users\" AS \"t0\" LIMIT $p1 OFFSET $p2", users.Limit(5).Offset(2).Compile());
    }

    [Fact]
    public void OrderBy_pins_null_ordering_to_PostgreSQLs()
    {
        var compiled = Db.Select<Stage2User>().OrderBy(user => user.Age).ThenByDescending(user => user.Id)
            .Select(user => user.Id).Compile();

        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"users\" AS \"t0\" "
            + "ORDER BY \"t0\".\"age\" ASC NULLS LAST, \"t0\".\"id\" DESC NULLS FIRST", compiled);
    }

    [Fact]
    public void Distinct_and_count()
    {
        AssertSql("SELECT DISTINCT \"t0\".\"name\" AS \"c0\" FROM \"users\" AS \"t0\"",
            Db.Select<Stage2User>().Select(user => user.Name).Distinct().Compile());
        AssertSql("SELECT COUNT(*) FROM \"users\" AS \"t0\"",
            Db.Compiler.CompileCount(new SelectQuery(Stage2User_Table())));
    }

    [Fact]
    public void Joins_render_the_presence_marker_as_a_boolean_literal()
    {
        var compiled = Db.Select<Stage2User>().LeftJoin<Stage2Order>((user, order) => user.Id == order.UserId)
            .Where(row => row.Right == null).Select(row => row.Left.Id).Compile();

        Assert.Contains("LEFT JOIN (SELECT \"id\", \"user_id\", \"amount\", \"note\", TRUE AS \"__chetah_present\" FROM \"orders\") AS \"t1\"", compiled.Sql);
        Assert.Contains("INNER JOIN", Db.Select<Stage2User>().InnerJoin<Stage2Order>((user, order) => user.Id == order.UserId).Compile().Sql);
    }

    [Fact]
    public void Aggregates_and_casts()
    {
        var compiled = Db.Select<Stage2Order>().GroupBy(order => order.UserId)
            .Select(order => new { order.UserId, Count = Sql.Count(), Total = Sql.Sum(order.Amount), Mean = Sql.Average(order.Amount) })
            .Compile();

        AssertSql("SELECT \"t0\".\"user_id\" AS \"c0\", COUNT(*) AS \"c1\", SUM(\"t0\".\"amount\") AS \"c2\", "
            + "AVG(\"t0\".\"amount\") AS \"c3\" FROM \"orders\" AS \"t0\" GROUP BY \"t0\".\"user_id\"", compiled);

        var widened = Db.Select<Stage2Order>().Select(order => (long)order.Id + order.Amount).Compile();
        Assert.Contains("CAST(\"t0\".\"id\" AS INTEGER)", widened.Sql);
    }

    [Fact]
    public void Insert_omits_a_column_that_is_DEFAULT_in_every_row()
    {
        var compiled = Db.Insert<Student>().Values(
            new { Id = DefaultValue.Value, FirstName = "Ada", Nickname = DefaultValue.Value }).Compile();

        AssertSql("INSERT INTO \"students\" (\"first_name\") VALUES ($p1)", compiled);
    }

    [Fact]
    public void Insert_of_only_defaults_is_DEFAULT_VALUES()
    {
        AssertSql("INSERT INTO \"notes\" DEFAULT VALUES", Db.Insert<Note>().Values(new { Id = DefaultValue.Value }).Compile());
        AssertSql("INSERT INTO \"notes\" DEFAULT VALUES", Db.Insert<Note>().DefaultValues().Compile());
    }

    [Fact]
    public void Insert_refuses_DEFAULT_it_cannot_omit()
    {
        var table = new Table("t", new Column[]
        {
            new Column<int>("id") { IsNullable = false },
            new Column<string?>("nickname") { HasDefault = true },
        });
        static InsertRow Row(SqlExpression nickname) => new(new Dictionary<string, SqlExpression>
        {
            ["id"] = new SqlValue(1, typeof(int)),
            ["nickname"] = nickname,
        });
        var compiler = new SqliteSqlCompiler();

        // DEFAULT in one row and a value in another cannot be expressed by omitting the column.
        var mixed = new InsertQuery(table) { Rows = [Row(new SqlValue("a", typeof(string))), Row(new SqlDefault(typeof(string)))] };
        Assert.Contains("DEFAULT", Assert.Throws<NotSupportedException>(() => compiler.Compile(mixed)).Message);

        var allDefault = new InsertQuery(table) { Rows = [Row(new SqlDefault(typeof(string))), Row(new SqlDefault(typeof(string)))] };
        AssertSql("INSERT INTO \"t\" (\"id\") VALUES ($p1), ($p2)", compiler.Compile(allDefault));

        var notes = Db.Insert<Note>().Values(new { Id = DefaultValue.Value }, new { Id = DefaultValue.Value });
        Assert.Throws<NotSupportedException>(() => notes.Compile());
    }

    [Fact]
    public void Update_and_conflict_refuse_DEFAULT()
    {
        Assert.Contains("DEFAULT", Assert.Throws<NotSupportedException>(
            () => Db.Update<Student>().Set(student => student.Nickname, "x").SetDefault(student => student.Status)
                .Where(student => student.Id == 1).Compile()).Message);
        Assert.Throws<NotSupportedException>(() => Db.Insert<Student>().Values(new { Id = 1, FirstName = "Ada" })
            .OnConflict(student => student.Id).DoUpdate(update => update.SetDefault(student => student.Status)).Compile());
    }

    [Fact]
    public void Upsert_do_update_and_do_nothing()
    {
        AssertSql("INSERT INTO \"users\" (\"id\", \"name\", \"age\") VALUES ($p1, $p2, $p3) "
            + "ON CONFLICT (\"id\") DO UPDATE SET \"name\" = EXCLUDED.\"name\", \"age\" = $p4",
            Db.Insert<Stage2User>().Values(new Stage2User(1, "Ada", 36))
                .OnConflict(user => user.Id).DoUpdate(update => update.SetExcluded(user => user.Name).Set(user => user.Age, 40))
                .Compile());
        AssertSql("INSERT INTO \"users\" (\"id\", \"name\", \"age\") VALUES ($p1, $p2, $p3) ON CONFLICT (\"id\") DO NOTHING",
            Db.Insert<Stage2User>().Values(new Stage2User(1, "Ada", 36)).OnConflict(user => user.Id).DoNothing().Compile());
        AssertSql("INSERT INTO \"users\" (\"id\", \"name\", \"age\") VALUES ($p1, $p2, $p3) ON CONFLICT DO NOTHING",
            Db.Insert<Stage2User>().Values(new Stage2User(1, "Ada", 36)).OnConflictDoNothing().Compile());
    }

    [Fact]
    public void Returning_on_insert_update_and_delete()
    {
        AssertSql("INSERT INTO \"notes\" (\"body\") VALUES ($p1) RETURNING \"id\" AS \"c0\"",
            Db.Insert<Note>().Values(new { Body = "x" }).Returning(note => note.Id).Compile());
        AssertSql("UPDATE \"notes\" SET \"body\" = $p1 WHERE \"id\" = $p2 RETURNING \"id\" AS \"c0\"",
            Db.Update<Note>().Set(note => note.Body, "y").Where(note => note.Id == 1).Returning(note => note.Id).Compile());
        AssertSql("DELETE FROM \"notes\" WHERE \"id\" = $p1 RETURNING \"body\" AS \"c0\"",
            Db.Delete<Note>().Where(note => note.Id == 1).Returning(note => note.Body).Compile());
    }

    [Fact]
    public void Update_from_joined_source()
    {
        var compiled = Db.Update<Stage2Order>().InnerJoin<Stage2User>((order, user) => user.Id == order.UserId)
            .Set(row => row.Left.Note, row => row.Right.Name).Where(row => row.Right.Age > 40).Compile();

        AssertSql("UPDATE \"orders\" AS \"t0\" SET \"note\" = \"t1\".\"name\" FROM \"users\" AS \"t1\" "
            + "WHERE (\"t1\".\"id\" = \"t0\".\"user_id\") AND ((\"t1\".\"age\" > $p1) IS TRUE)", compiled);
    }

    [Fact]
    public void Joined_delete_becomes_rowid_in_subselect()
    {
        var compiled = Db.Delete<Stage2User>().InnerJoin<Stage2Order>((user, order) => order.UserId == user.Id)
            .Where(row => row.Right.Amount >= 10).Compile();

        AssertSql("DELETE FROM \"users\" WHERE rowid IN (SELECT \"t0\".rowid FROM \"users\" AS \"t0\" , \"orders\" AS \"t1\" "
            + "WHERE (\"t1\".\"user_id\" = \"t0\".\"id\") AND (\"t1\".\"amount\" >= $p1))", compiled);
    }

    [Fact]
    public void Joined_delete_returning_reads_the_target_bare_and_refuses_joined_columns()
    {
        var own = Db.Delete<Stage2User>().InnerJoin<Stage2Order>((user, order) => order.UserId == user.Id)
            .Where(row => row.Right.Amount >= 10).Returning(row => row.Left.Name).Compile();
        Assert.EndsWith(") RETURNING \"name\" AS \"c0\"", own.Sql);

        var joined = Db.Delete<Stage2User>().InnerJoin<Stage2Order>((user, order) => order.UserId == user.Id)
            .Where(row => row.Right.Amount >= 10).Returning(row => row.Right.Amount);
        Assert.Contains("RETURNING", Assert.Throws<NotSupportedException>(() => joined.Compile()).Message);
    }

    [Fact]
    public void Update_from_returning_reads_the_target_bare_and_refuses_joined_columns()
    {
        var own = Db.Update<Stage2Order>().InnerJoin<Stage2User>((order, user) => user.Id == order.UserId)
            .Set(row => row.Left.Note, "x").Where(row => row.Right.Age > 40).Returning(row => row.Left.Id).Compile();
        Assert.EndsWith(" RETURNING \"id\" AS \"c0\"", own.Sql);

        var joined = Db.Update<Stage2Order>().InnerJoin<Stage2User>((order, user) => user.Id == order.UserId)
            .Set(row => row.Left.Note, "x").Where(row => row.Right.Age > 40).Returning(row => row.Right.Name);
        Assert.Contains("RETURN", Assert.Throws<NotSupportedException>(() => joined.Compile()).Message);
    }

    [Fact]
    public void Joined_delete_needs_an_addressable_rowid()
    {
        var table = new Table("t", new Column[] { new Column<int>("rowid"), new Column<int>("_rowid_"), new Column<int>("oid") });
        var other = new Table("o", new Column[] { new Column<int>("id") });
        var query = new DeleteQuery(table)
        {
            Joins = [new JoinClause(JoinKind.Inner, 1, other, new SqlBinary(SqlBinaryOperator.Equal,
                new SqlColumn(0, "rowid", typeof(int), false), new SqlColumn(1, "id", typeof(int), false), typeof(bool), false))],
        };

        Assert.Throws<NotSupportedException>(() => new SqliteSqlCompiler().Compile(query));
    }

    [Fact]
    public void Joined_delete_avoids_a_column_named_rowid()
    {
        var table = new Table("t", new Column[] { new Column<int>("rowid"), new Column<int>("v") });
        var other = new Table("o", new Column[] { new Column<int>("id") });
        var query = new DeleteQuery(table)
        {
            Joins = [new JoinClause(JoinKind.Inner, 1, other, new SqlBinary(SqlBinaryOperator.Equal,
                new SqlColumn(0, "v", typeof(int), false), new SqlColumn(1, "id", typeof(int), false), typeof(bool), false))],
        };

        Assert.StartsWith("DELETE FROM \"t\" WHERE _rowid_ IN (SELECT \"t0\"._rowid_ FROM", new SqliteSqlCompiler().Compile(query).Sql);
    }

    // ---------- decimal (stored as TEXT) ----------

    [Fact]
    public void Decimal_equality_inequality_in_and_null_checks_are_supported()
    {
        var measurements = Db.Select<Measurement>();
        decimal[] prices = [1.5m, 2m];

        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"measurements\" AS \"t0\" WHERE \"t0\".\"price\" = $p1",
            measurements.Where(m => m.Price == 1.5m).Select(m => m.Id).Compile());
        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"measurements\" AS \"t0\" WHERE \"t0\".\"price\" <> $p1",
            measurements.Where(m => m.Price != 1.5m).Select(m => m.Id).Compile());
        AssertSql("SELECT \"t0\".\"id\" AS \"c0\" FROM \"measurements\" AS \"t0\" WHERE \"t0\".\"price\" IN ($p1, $p2)",
            measurements.Where(m => prices.Contains(m.Price)).Select(m => m.Id).Compile());
        Assert.Contains("IS NULL", Db.Select<Measurement>().Where(m => m.Note == null).Compile().Sql);
    }

    [Fact]
    public void Decimal_ordering_range_and_arithmetic_are_refused()
    {
        var measurements = Db.Select<Measurement>();

        Assert.Contains("decimal", Assert.Throws<NotSupportedException>(
            () => measurements.OrderBy(m => m.Price).Compile()).Message);
        Assert.Throws<NotSupportedException>(() => measurements.OrderByDescending(m => m.Price).Compile());
        Assert.Throws<NotSupportedException>(() => measurements.Where(m => m.Price > 1m).Compile());
        Assert.Throws<NotSupportedException>(() => measurements.Where(m => m.Price <= 1m).Compile());
        Assert.Throws<NotSupportedException>(() => measurements.Where(m => 1m < m.Price).Compile());
        Assert.Throws<NotSupportedException>(() => measurements.Select(m => m.Price + 1m).Compile());
        Assert.Throws<NotSupportedException>(() => measurements.Select(m => m.Price * 2m).Compile());
        Assert.Throws<NotSupportedException>(() => measurements.Select(m => m.Price / 2m).Compile());
        Assert.Throws<NotSupportedException>(() => measurements.Select(m => -m.Price).Compile());
        Assert.Throws<NotSupportedException>(() => measurements.Select(m => (int)m.Price).Compile());
    }

    [Fact]
    public void Decimal_aggregates_are_refused()
    {
        // The shared validation already limits SUM/AVG/MIN/MAX to integer arguments.
        var measurements = Db.Select<Measurement>();
        Assert.ThrowsAny<Exception>(() => measurements.GroupBy(m => m.Note)
            .Select(m => new { m.Note, Total = Sql.Max(m.Price) }).Compile());
        Assert.ThrowsAny<Exception>(() => measurements.GroupBy(m => m.Note)
            .Select(m => new { m.Note, Total = Sql.Min(m.Price) }).Compile());
    }

    [Fact]
    public void Numeric_decimals_from_aggregates_stay_usable()
    {
        // SUM(bigint) is typed decimal, but SQLite computes an INTEGER: comparing it with an integer is fine.
        var compiled = Db.Select<TestWidgets>().GroupBy(widget => widget.Active)
            .Having(widget => Sql.Sum(widget.Quantity) >= 20)
            .Select(widget => new { widget.Active, Total = Sql.Sum(widget.Quantity) }).Compile();

        Assert.Contains("HAVING (SUM(\"t0\".\"quantity\") >= CAST($p1 AS NUMERIC)) IS TRUE", compiled.Sql);
        Assert.Throws<NotSupportedException>(() => Db.Select<TestWidgets>().GroupBy(widget => widget.Active)
            .Having(widget => Sql.Sum(widget.Quantity) >= 20m)
            .Select(widget => new { widget.Active, Total = Sql.Sum(widget.Quantity) }).Compile());
    }

    [Fact]
    public void Capabilities_describe_the_dialect()
    {
        var capabilities = new SqliteProvider("Data Source=/nonexistent/x.db").Capabilities;

        Assert.True(capabilities.SupportsReturning);
        Assert.True(capabilities.SupportsUpdateFrom);
        Assert.False(capabilities.SupportsDeleteUsing);
    }

    private static Table Stage2User_Table() =>
        new("users", new Column[] { new Column<int>("id") { IsNullable = false }, new Column<string>("name") { IsNullable = false }, new Column<int?>("age") });
}

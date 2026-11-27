using Chetah.Db;

namespace Chetah.Sqlite.Tests.Migrations;

public sealed class SqliteCatalogTests
{
    [Fact]
    public void Reads_an_enum_check_and_keeps_quoted_values()
    {
        var features = SqlTableParser.Analyze("""CREATE TABLE "t" (a TEXT NOT NULL CHECK ("a" IN ('x', 'y''z')), b INT DEFAULT 'CHECK (b > 0)')""");

        Assert.Empty(features.Problems);
        Assert.Equal(["x", "y'z"], features.Enums["a"]);
    }

    [Theory]
    [InlineData("CREATE TABLE t (a INT CHECK (a > 0))", "CHECK constraints")]
    [InlineData("CREATE TABLE t (a TEXT, CHECK (a IN ('x')))", "CHECK constraints")]
    [InlineData("CREATE TABLE t (a TEXT CHECK (b IN ('x')), b TEXT)", "CHECK constraints")]
    [InlineData("CREATE TABLE t (a INT CHECK (a IN (1, 2)))", "CHECK constraints")]
    [InlineData("CREATE TABLE t (a TEXT COLLATE NOCASE)", "COLLATE clauses")]
    [InlineData("CREATE TABLE t (a INT PRIMARY KEY ON CONFLICT REPLACE)", "ON CONFLICT clauses")]
    [InlineData("CREATE TABLE t (a INT, b INT REFERENCES p(id) DEFERRABLE INITIALLY DEFERRED)", "DEFERRABLE foreign keys")]
    public void Flags_what_a_rebuild_could_not_carry(string sql, string problem)
    {
        Assert.Equal([problem], SqlTableParser.Analyze(sql).Problems);
    }

    [Fact]
    public void Ignores_what_only_looks_like_a_problem()
    {
        var features = SqlTableParser.Analyze(
            """CREATE TABLE t (id INTEGER PRIMARY KEY AUTOINCREMENT, "check" TEXT DEFAULT 'COLLATE', c INT REFERENCES p(id) ON DELETE CASCADE NOT DEFERRABLE) -- tail""");

        Assert.Empty(features.Problems);
        Assert.True(features.Autoincrement);
    }

    [Theory]
    [InlineData("INTEGER", "integer")]
    [InlineData("bigint", "integer")]
    [InlineData("UNSIGNED BIG INT", "integer")]
    [InlineData("VARCHAR( 255 )", "text")]
    [InlineData("CLOB", "text")]
    [InlineData("DOUBLE PRECISION", "real")]
    [InlineData("FLOAT", "real")]
    [InlineData("BLOB", "blob")]
    [InlineData("", "blob")]
    [InlineData("BOOLEAN", "boolean")]
    [InlineData("BOOLEAN_INT", "boolean")]
    [InlineData("UUID_TEXT", "uuid")]
    [InlineData("timestamptz", "timestamptz")]
    [InlineData("TIMESTAMP", "timestamp")]
    [InlineData("NUMERIC_TEXT", "numeric")]
    [InlineData("NUMERIC_TEXT(10,2)", "numeric(10, 2)")]
    [InlineData("NUMERIC_TEXT( 10 )", "numeric(10)")]
    [InlineData("DATETIME", "datetime")]
    [InlineData("DECIMAL(10,2)", "decimal(10,2)")]
    public void Maps_declared_types_to_the_catalog_vocabulary(string declared, string expected) =>
        Assert.Equal(expected, SqliteTypes.FromDeclared(declared));

    [Theory]
    [InlineData("boolean", "BOOLEAN_INT")]
    [InlineData("integer", "INTEGER")]
    [InlineData("real", "REAL")]
    [InlineData("text", "TEXT")]
    [InlineData("uuid", "UUID_TEXT")]
    [InlineData("timestamp", "timestamp")]
    [InlineData("timestamptz", "timestamptz")]
    [InlineData("blob", "BLOB")]
    [InlineData("numeric", "NUMERIC_TEXT")]
    [InlineData("numeric(10, 2)", "NUMERIC_TEXT(10,2)")]
    [InlineData("enum('a', 'b')", "TEXT")]
    public void Declared_types_read_back_as_the_same_catalog_type(string catalog, string declared)
    {
        Assert.Equal(declared, SqliteTypes.Declared(catalog));
        if (!catalog.StartsWith("enum", StringComparison.Ordinal))
            Assert.Equal(catalog, SqliteTypes.FromDeclared(declared));
    }

    [Theory]
    [InlineData("numeric(10, 2)", "numeric(12, 2)", true)]
    [InlineData("numeric(10, 2)", "numeric(12, 4)", false)]
    [InlineData("numeric(10, 2)", "numeric(8, 2)", false)]
    [InlineData("numeric(10, 2)", "numeric", true)]
    [InlineData("numeric", "numeric(10, 2)", false)]
    [InlineData("enum('a')", "enum('a', 'b')", true)]
    [InlineData("enum('a', 'b')", "enum('a')", false)]
    [InlineData("integer", "text", false)]
    public void Widening_never_changes_a_stored_value(string live, string declared, bool widening) =>
        Assert.Equal(widening, SqliteTypes.IsWidening(live, declared));

    [Theory]
    [InlineData("'pending'", "text", "'pending'")]
    [InlineData("'pending'::text", "text", "'pending'")]
    [InlineData("'it''s'", "text", "'it''s'")]
    [InlineData("0", "integer", "0")]
    [InlineData("'5'", "integer", "5")]
    [InlineData("1.5", "real", "1.5")]
    [InlineData("0", "numeric(10, 2)", "'0'")]
    [InlineData("1.50", "numeric(10, 2)", "'1.50'")]
    [InlineData("true", "boolean", "1")]
    [InlineData("false", "boolean", "0")]
    [InlineData("'t'", "boolean", "1")]
    [InlineData("NULL", "text", "NULL")]
    [InlineData("'A0EEBC99-9C0B-4EF8-BB6D-6BB9BD380A11'", "uuid", "'a0eebc99-9c0b-4ef8-bb6d-6bb9bd380a11'")]
    [InlineData("'2020-01-02 03:04:05'", "timestamptz", "'2020-01-02 03:04:05'")]
    [InlineData("'2020-01-02T03:04:05.123Z'", "timestamp", "'2020-01-02 03:04:05.123'")]
    [InlineData("now()", "timestamptz", "CURRENT_TIMESTAMP")]
    [InlineData("CURRENT_TIMESTAMP", "timestamp", "CURRENT_TIMESTAMP")]
    [InlineData("now() at time zone 'utc'", "timestamp", "CURRENT_TIMESTAMP")]
    [InlineData("clock_timestamp()", "timestamptz", "CURRENT_TIMESTAMP")]
    public void Maps_the_defaults_that_have_an_exact_equivalent(string sql, string type, string expected) =>
        Assert.Equal(expected, SqliteDefaults.Map(sql, type, out var problem) ?? problem);

    [Theory]
    [InlineData("now()", "text")]
    [InlineData("now()", "integer")]
    [InlineData("'maybe'", "boolean")]
    [InlineData("'abc'", "integer")]
    [InlineData("'abc'", "numeric(10, 2)")]
    [InlineData("'2020-01-02 03:04:05+02'", "timestamptz")]
    [InlineData("'x'", "blob")]
    [InlineData("gen_random_uuid()", "text")]
    [InlineData("random()", "real")]
    [InlineData("1 + 1", "integer")]
    public void Refuses_defaults_without_an_exact_equivalent(string sql, string type)
    {
        Assert.Null(SqliteDefaults.Map(sql, type, out var problem));
        Assert.Contains("SQLite", problem);
    }

    [Fact]
    public void Maps_gen_random_uuid_to_a_version_4_expression()
    {
        var mapped = SqliteDefaults.Map("gen_random_uuid()", "uuid", out _);

        Assert.StartsWith("(lower(hex(randomblob(4)))", mapped);
        Assert.True(SqliteDefaults.IsExpression(mapped!));
        Assert.True(SqliteDefaults.IsExpression("CURRENT_TIMESTAMP"));
        Assert.False(SqliteDefaults.IsExpression("'x'"));
    }

    [Theory]
    [InlineData("(strftime('%Y',   'now'))", "strftime('%Y', 'now')")]
    [InlineData("  'a   b' ", "'a   b'")]
    [InlineData("(1) + (2)", "(1) + (2)")]
    [InlineData("((1))", "1")]
    public void Normalizes_defaults_for_comparison(string raw, string expected) =>
        Assert.Equal(expected, SqliteDefaults.Normalize(raw));
}

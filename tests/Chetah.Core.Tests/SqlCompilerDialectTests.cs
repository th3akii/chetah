namespace Chetah;

public class SqlCompilerDialectTests
{
    private sealed class FakeDialect : SqlCompiler
    {
        protected override string DialectName => "Fake";
        protected override string RenderParameter(int ordinal) => $"@p{ordinal}";
        protected override string CastTypeName(Type clrType) => "INT";
        protected override string QuoteIdentifier(string identifier) => $"`{identifier}`";
        protected override string RenderLimitOffset(string? limit, string? offset) =>
            $" LIMIT {limit ?? "-1"} OFFSET {offset}";
        protected override void ValidateNode(SqlExpression node)
        {
            if (node is SqlLike)
                throw new NotSupportedException("Fake has no LIKE.");
        }
    }

    private static readonly Table Users = new("users", [new Column("id", typeof(int)), new Column("name", typeof(string))]);

    [Fact]
    public void Hooks_flow_through_select_compilation()
    {
        var query = new SelectQuery(Users)
        {
            Predicate = new SqlBinary(
                SqlBinaryOperator.Equal,
                new SqlColumn(0, "id", typeof(int), false),
                new SqlValue(7, typeof(int)),
                typeof(bool),
                false),
            Offset = 2,
        };

        var compiled = new FakeDialect().Compile(query);

        Assert.Equal(
            "SELECT `t0`.`id`, `t0`.`name` FROM `users` AS `t0` WHERE `t0`.`id` = @p1 LIMIT -1 OFFSET @p2",
            compiled.Sql);
        Assert.Equal([7, 2], compiled.Parameters.Select(parameter => parameter.Value));
    }

    [Fact]
    public void ValidateNode_hook_rejects_unsupported_construct()
    {
        var query = new SelectQuery(Users)
        {
            Predicate = new SqlLike(new SqlColumn(0, "name", typeof(string), false), "a", LikeMatchKind.Contains),
        };

        Assert.Throws<NotSupportedException>(() => new FakeDialect().Compile(query));
    }
}

using System.Text;

namespace Chetah.Sqlite;

/// <summary>
/// The SQLite dialect of the shared <see cref="SqlCompiler"/>. Needs SQLite 3.35+ (RETURNING; UPDATE FROM
/// is 3.33, NULLS LAST 3.30) — every Microsoft.Data.Sqlite build ships a newer engine. Where SQLite
/// cannot match the PostgreSQL semantics the compiler throws <see cref="NotSupportedException"/>:
/// <list type="bullet">
/// <item>Parameters are named <c>$p1…</c>; identifiers are double-quoted; booleans are 1/0 (TRUE/FALSE keywords).</item>
/// <item>Null-safe equality is <c>IS</c>/<c>IS NOT</c>. ORDER BY adds <c>NULLS LAST</c>/<c>NULLS FIRST</c> so NULL
/// ordering matches PostgreSQL (SQLite's default is the opposite).</item>
/// <item>LIKE is ASCII case-insensitive in SQLite, so Contains/StartsWith/EndsWith compile to
/// <c>instr</c>/<c>substr</c> comparisons, which are exact and case-sensitive like PostgreSQL's. The wildcards of
/// the user's text are never special.</item>
/// <item><c>LIMIT -1 OFFSET n</c> when only an offset is given.</item>
/// <item>No <c>DEFAULT</c> keyword: an INSERT column that is DEFAULT in every row is omitted; DEFAULT in UPDATE SET
/// or ON CONFLICT SET, or in only some rows, is refused.</item>
/// <item>Upsert is <c>ON CONFLICT (target) DO UPDATE SET c = excluded."c"</c> / <c>DO NOTHING</c>. Only INSERT … VALUES
/// exists, so SQLite's INSERT … SELECT … ON CONFLICT parsing ambiguity never arises.</item>
/// <item>DELETE with joined sources has no USING: it becomes
/// <c>DELETE FROM t WHERE rowid IN (SELECT t0.rowid FROM t AS t0, … WHERE …)</c>. WITHOUT ROWID tables are not supported
/// (SQLite reports no such column at execution).</item>
/// <item>RETURNING reads the written table's own columns, bare (SQLite accepts neither its alias nor a FROM source there):
/// <c>UPDATE … FROM</c> and joined DELETE refuse a RETURNING that reads a joined source.</item>
/// <item>decimal is stored as TEXT (canonical invariant form, so equal values have equal text). Equality, inequality,
/// IN and IS NULL work; ORDER BY, &lt; &lt;= &gt; &gt;=, arithmetic and casts to int/long on such a value are refused,
/// because text comparison and truncating casts would give PostgreSQL-different answers. Numeric decimals
/// (AVG results, SUM of bigint) are plain SQLite numbers and unaffected.</item>
/// <item>String ordering and MIN/MAX use SQLite's binary collation, not a locale collation.</item>
/// </list>
/// One instance serves every SQLite engine (Microsoft.Data.Sqlite today, a libSQL/Turso adapter later).
/// </summary>
public sealed class SqliteSqlCompiler : SqlCompiler
{
    protected override string DialectName => "SQLite";

    protected override bool SupportsDefaultKeyword => false;

    protected override string RenderParameter(int ordinal) => $"$p{ordinal}";

    protected override string CastTypeName(Type clrType) =>
        clrType == typeof(int) || clrType == typeof(long) ? "INTEGER"
        : clrType == typeof(decimal) ? "NUMERIC"
        : throw new InvalidOperationException($"No SQLite cast target for {clrType.Name}.");

    protected override string RenderNullSafeEquality(string left, string right, bool negated) =>
        $"{left} IS {(negated ? "NOT " : "")}{right}";

    protected override string RenderLike(string input, string pattern, LikeMatchKind kind) => kind switch
    {
        LikeMatchKind.Contains => $"instr({input}, {pattern}) > 0",
        LikeMatchKind.StartsWith => $"substr({input}, 1, length({pattern})) = {pattern}",
        // A start past the end yields '' (the empty suffix) and a negative start only ever yields something shorter than the pattern.
        LikeMatchKind.EndsWith => $"substr({input}, length({input}) - length({pattern}) + 1) = {pattern}",
        _ => throw new NotSupportedException($"Unsupported LIKE match kind {kind}."),
    };

    protected override string LikePatternText(string pattern, LikeMatchKind kind) => pattern;

    protected override string RenderLimitOffset(string? limit, string? offset) =>
        (limit is null ? " LIMIT -1" : $" LIMIT {limit}") + (offset is null ? "" : $" OFFSET {offset}");

    protected override string RenderOrderTerm(string expression, bool descending) =>
        descending ? $"{expression} DESC NULLS FIRST" : $"{expression} ASC NULLS LAST";

    protected override string RenderDefault() =>
        throw new NotSupportedException(
            "SQLite has no DEFAULT keyword in VALUES or SET. Omit the column from the INSERT (an INSERT column that is "
            + "DEFAULT in every row is omitted automatically) or assign an explicit value.");

    protected override void ValidateNode(SqlExpression node)
    {
        switch (node)
        {
            case SqlBinary { Operator: SqlBinaryOperator.Equal or SqlBinaryOperator.NotEqual } equality
                when IsTextDecimal(equality.Left) != IsTextDecimal(equality.Right):
                throw DecimalNotSupported("compared with a value that is not a stored decimal");

            case SqlBinary
                {
                    Operator: SqlBinaryOperator.LessThan or SqlBinaryOperator.LessThanOrEqual
                        or SqlBinaryOperator.GreaterThan or SqlBinaryOperator.GreaterThanOrEqual,
                } relational
                when IsTextDecimal(relational.Left) || IsTextDecimal(relational.Right):
                throw DecimalNotSupported("compared with <, <=, > or >=");

            case SqlBinary
                {
                    Operator: SqlBinaryOperator.Add or SqlBinaryOperator.Subtract
                        or SqlBinaryOperator.Multiply or SqlBinaryOperator.Divide,
                } arithmetic
                when IsDecimal(arithmetic):
                throw DecimalNotSupported("used in arithmetic");

            case SqlUnary { Operator: SqlUnaryOperator.Negate } negation when IsDecimal(negation):
                throw DecimalNotSupported("negated");

            case SqlCast cast
                when Unwrap(cast.ClrType) != Unwrap(cast.Operand.ClrType) && IsTextDecimal(cast.Operand):
                throw DecimalNotSupported($"cast to {Unwrap(cast.ClrType).Name}");

            case SqlIn membership when IsDecimal(membership.Input) && !IsTextDecimal(membership.Input):
                throw DecimalNotSupported("tested with IN against a computed number");
        }
    }

    protected override void ValidateOrdering(SqlExpression expression)
    {
        if (IsTextDecimal(expression))
            throw DecimalNotSupported("used in ORDER BY");
    }

    protected override void AppendUpdateSources(StringBuilder sql, Compilation fragments, UpdateQuery query)
    {
        base.AppendUpdateSources(sql, fragments, query);
        if (query.Joins.Count == 0)
            return;

        RequireTargetColumnsOnly(query.Returning, query.Joins,
            "SQLite's UPDATE … FROM cannot RETURN a column of a FROM source, only the updated table's own columns.");
        // SQLite's RETURNING cannot use the target's alias either: it reads the target's columns bare.
        fragments.RenderSourceZeroBare = true;
    }

    protected override void AppendDeleteStatement(StringBuilder sql, Compilation fragments, DeleteQuery query)
    {
        if (query.Joins.Count == 0)
        {
            base.AppendDeleteStatement(sql, fragments, query);
            return;
        }

        RequireTargetColumnsOnly(query.Returning, query.Joins,
            "SQLite rewrites a joined DELETE to DELETE … WHERE rowid IN (SELECT …), so RETURNING can only read "
            + "the deleted table's own columns, not a joined source's.");

        var rowid = new[] { "rowid", "_rowid_", "oid" }
                .FirstOrDefault(alias => query.Table.Columns.All(column =>
                    !string.Equals(column.Name, alias, StringComparison.OrdinalIgnoreCase)))
            ?? throw new NotSupportedException(
                $"Table '{query.Table.Name}' has columns named rowid, _rowid_ and oid, so a joined DELETE cannot address its rows.");

        sql.Append("DELETE FROM ").Append(QuoteIdentifier(query.Table.Name))
            .Append(" WHERE ").Append(rowid)
            .Append(" IN (SELECT ").Append(QuoteIdentifier("t0")).Append('.').Append(rowid)
            .Append(" FROM ").Append(QuoteIdentifier(query.Table.Name)).Append(" AS ").Append(QuoteIdentifier("t0"));
        AppendJoinSources(sql, fragments, query.Joins, query.Predicate, ",");
        sql.Append(')');

        // The outer DELETE has no alias, so RETURNING reads the target's columns bare.
        fragments.RenderSourceZeroBare = true;
    }

    private static void RequireTargetColumnsOnly(ReturningClause? returning, IReadOnlyList<JoinClause> joins, string message)
    {
        if (returning is not null
            && returning.Items.Any(item => joins.Any(join => ReferencesSource(item.Expression, join.SourceId))))
            throw new NotSupportedException(message);
    }

    private static Type Unwrap(Type type) => Nullable.GetUnderlyingType(type) ?? type;

    private static bool IsDecimal(SqlExpression expression) => Unwrap(expression.ClrType) == typeof(decimal);

    /// <summary>True for a decimal that SQLite holds as TEXT: a column, a parameter, or a CASE/COALESCE/unwrap of one.</summary>
    private static bool IsTextDecimal(SqlExpression expression) => IsDecimal(expression) && expression switch
    {
        SqlAggregate => false,
        SqlCast cast => Unwrap(cast.ClrType) == Unwrap(cast.Operand.ClrType) && IsTextDecimal(cast.Operand),
        SqlCase caseExpression => IsTextDecimal(caseExpression.IfTrue) || IsTextDecimal(caseExpression.IfFalse),
        SqlBinary { Operator: SqlBinaryOperator.Coalesce } coalesce => IsTextDecimal(coalesce.Left) || IsTextDecimal(coalesce.Right),
        _ => true,
    };

    private static NotSupportedException DecimalNotSupported(string what) =>
        new($"SQLite stores decimal as TEXT, so a decimal cannot be {what}: text comparison and truncating casts differ "
            + "from PostgreSQL's numeric semantics. Equality, inequality, IN and IS NULL on decimal are supported.");
}

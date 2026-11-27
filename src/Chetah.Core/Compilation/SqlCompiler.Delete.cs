using System.Text;

namespace Chetah;

public abstract partial class SqlCompiler
{
    /// <summary>
    /// Compiles an immutable <see cref="DeleteQuery"/> into one parameterized statement
    /// (PostgreSQL form: <c>DELETE FROM target [AS t0] [USING joins] [WHERE predicate] [RETURNING …]</c>;
    /// the target, sources and WHERE come from <see cref="AppendDeleteStatement"/>). The join
    /// sources, their moved conditions and the WHERE clause are assembled by the same helper UPDATE
    /// uses, so the two statements cannot drift; the predicate and the RETURNING projection share one
    /// parameter slot list in SQL order and reuse the SELECT renderer. With a join the target is
    /// aliased <c>t0</c> and every source reference is qualified, which keeps joined columns usable in
    /// both the predicate and RETURNING. PostgreSQL deletes each target row at most once however many
    /// source rows match, so the affected count is deleted rows and RETURNING yields one row per
    /// deleted row.
    /// </summary>
    public CompiledQuery Compile(DeleteQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);

        ValidateWriteJoins(query.Joins, "DELETE");

        var aliased = query.Joins.Count > 0;
        var returning = query.Returning?.Items;
        var fragments = new Compilation(
            this,
            new SelectQuery(query.Table)
            {
                Joins = query.Joins,
                Projection = returning,
                Predicate = query.Predicate,
            })
        {
            RenderSourceZeroBare = !aliased,
        };
        fragments.PrepareFragments();

        var sql = new StringBuilder();
        AppendDeleteStatement(sql, fragments, query);

        if (returning is { } items)
            AppendReturning(sql, fragments, items);

        return new CompiledQuery(sql.ToString(), fragments.ParameterSnapshot());
    }
}

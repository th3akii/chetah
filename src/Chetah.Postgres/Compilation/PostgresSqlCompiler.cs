namespace Chetah.Postgres;

/// <summary>
/// Adapts the concrete PostgreSQL statement compilers to the provider-neutral compiler contract, so
/// one instance serves every PostgreSQL engine (Npgsql today, a wire-compatible adapter later).
/// </summary>
public sealed class PostgresSqlCompiler : ISqlCompiler
{
    public CompiledQuery Compile(SelectQuery query) => PostgresCompiler.Compile(query);

    public CompiledQuery Compile(InsertQuery query) => PostgresInsertCompiler.Compile(query);

    public CompiledQuery Compile(UpdateQuery query) => PostgresUpdateCompiler.Compile(query);

    public CompiledQuery Compile(DeleteQuery query) => PostgresDeleteCompiler.Compile(query);

    public CompiledQuery CompileCount(SelectQuery query) => PostgresCompiler.CompileCount(query);
}

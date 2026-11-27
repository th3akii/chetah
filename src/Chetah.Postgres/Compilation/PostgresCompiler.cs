namespace Chetah.Postgres;

/// <summary>Compiles <see cref="SelectQuery"/> trees to parameterized PostgreSQL through <see cref="PostgresSqlCompiler"/>.</summary>
public static class PostgresCompiler
{
    private static readonly PostgresSqlCompiler Compiler = new();

    public static CompiledQuery Compile(SelectQuery query) => Compiler.Compile(query);
}

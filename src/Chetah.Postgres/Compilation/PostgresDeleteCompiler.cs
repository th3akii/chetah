namespace Chetah.Postgres;

/// <summary>Compiles <see cref="DeleteQuery"/> trees to parameterized PostgreSQL through <see cref="PostgresSqlCompiler"/>.</summary>
public static class PostgresDeleteCompiler
{
    private static readonly PostgresSqlCompiler Compiler = new();

    public static CompiledQuery Compile(DeleteQuery query) => Compiler.Compile(query);
}

namespace Chetah.Postgres;

/// <summary>Compiles <see cref="UpdateQuery"/> trees to parameterized PostgreSQL through <see cref="PostgresSqlCompiler"/>.</summary>
public static class PostgresUpdateCompiler
{
    private static readonly PostgresSqlCompiler Compiler = new();

    public static CompiledQuery Compile(UpdateQuery query) => Compiler.Compile(query);
}

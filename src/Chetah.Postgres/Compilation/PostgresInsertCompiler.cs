namespace Chetah.Postgres;

/// <summary>Compiles <see cref="InsertQuery"/> trees to parameterized PostgreSQL through <see cref="PostgresSqlCompiler"/>.</summary>
public static class PostgresInsertCompiler
{
    private static readonly PostgresSqlCompiler Compiler = new();

    public static CompiledQuery Compile(InsertQuery query) => Compiler.Compile(query);
}

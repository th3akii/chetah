namespace Chetah.Postgres;

/// <summary>
/// The PostgreSQL dialect of the shared <see cref="SqlCompiler"/>: numbered <c>$n</c> parameters and
/// PostgreSQL cast type names. Every other construct — <c>FROM</c>/<c>USING</c> write sources,
/// <c>RETURNING</c>, <c>EXCLUDED</c>, <c>IS DISTINCT FROM</c> — is the base compiler's default form.
/// One instance serves every PostgreSQL engine (Npgsql today, a wire-compatible adapter later).
/// </summary>
public sealed class PostgresSqlCompiler : SqlCompiler
{
    protected override string DialectName => "PostgreSQL";

    protected override string RenderParameter(int ordinal) => $"${ordinal}";

    protected override string CastTypeName(Type clrType) =>
        clrType == typeof(int) ? "integer"
        : clrType == typeof(long) ? "bigint"
        : clrType == typeof(decimal) ? "numeric"
        : throw new InvalidOperationException($"No PostgreSQL cast target for {clrType.Name}.");
}

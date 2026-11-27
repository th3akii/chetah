using System.Data.Common;

namespace Chetah;

/// <summary>
/// One database engine: its SQL compiler, its connections and its parameter type mapping.
/// Implementations live outside Chetah.Core, which never references a driver.
/// </summary>
public abstract class DatabaseProvider
{
    public abstract ISqlCompiler Compiler { get; }

    public abstract ProviderCapabilities Capabilities { get; }

    /// <summary>Opens a configured connection; the caller disposes it.</summary>
    public abstract ValueTask<DbConnection> OpenConnectionAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Maps every parameter to this provider's type and value form. Runs before a connection opens,
    /// so a value the provider cannot represent — an ambiguous DateTime, say — is refused without I/O.
    /// </summary>
    public abstract IReadOnlyList<DbParameter> ResolveParameters(CompiledQuery query);

    /// <summary>Adds the resolved parameters to the statement, in encounter order.</summary>
    public virtual void BindParameters(DbCommand command, IReadOnlyList<DbParameter> parameters)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(parameters);

        foreach (var parameter in parameters)
            command.Parameters.Add(parameter);
    }

    /// <summary>Wraps the reader so a provider can normalize the values it stores differently.</summary>
    public virtual DbDataReader WrapReader(DbDataReader reader) => reader;
}

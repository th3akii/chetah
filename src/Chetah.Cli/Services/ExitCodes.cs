namespace Chetah.Cli.Services;

/// <summary>The process exit codes of <c>chetah</c>. Part of the public contract: CI gates on them.</summary>
internal static class ExitCodes
{
    /// <summary>The command did what it was asked.</summary>
    public const int Ok = 0;

    /// <summary>The command ran and failed or refused: a database error, a rolled-back migration, an
    /// unconfirmed destructive change, an invalid schema.</summary>
    public const int Failed = 1;

    /// <summary>The command could not start: bad arguments, a missing or invalid <c>chetah.json</c>,
    /// a missing schema file or connection string. Nothing was read from the database.</summary>
    public const int Usage = 2;

    /// <summary><c>migrate diff --check</c> found a migration to generate.</summary>
    public const int ChangesPending = 3;

    /// <summary>Interrupted (Ctrl+C or a canceled prompt) before the command finished.</summary>
    public const int Canceled = 130;
}

/// <summary>A usage or configuration problem found before any operation ran. Front ends report
/// <see cref="Exception.Message"/> and exit with <see cref="ExitCode"/>.</summary>
internal sealed class ChetahException(string message, int exitCode = ExitCodes.Usage) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
}

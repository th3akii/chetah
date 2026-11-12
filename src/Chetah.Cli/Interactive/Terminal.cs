namespace Chetah.Cli.Interactive;

/// <summary>Whether a person can answer prompts. Redirected input or output, or a CI environment,
/// means no: commands then answer from flags only and never wait for input.</summary>
internal static class Terminal
{
    public static bool IsInteractive =>
        !Console.IsInputRedirected
        && !Console.IsOutputRedirected
        && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CI"));
}

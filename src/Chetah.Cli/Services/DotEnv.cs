namespace Chetah.Cli.Services;

/// <summary>A small <c>.env</c> reader: <c>KEY=VALUE</c> lines, <c>#</c> comments, an optional
/// <c>export</c> prefix and single- or double-quoted values. It is deliberately not dotenv-complete:
/// interpolation, escapes and multi-line values are not interpreted.</summary>
internal static class DotEnv
{
    public const string FileName = ".env";

    /// <summary>Loads <c>root/.env</c> into the process environment. A missing file is not an error,
    /// and a variable already set in the environment wins.</summary>
    public static void Apply(string root)
    {
        var path = Path.Combine(root, FileName);
        if (!File.Exists(path))
            return;

        foreach (var (key, value) in Parse(File.ReadLines(path)))
        {
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(key)))
                Environment.SetEnvironmentVariable(key, value);
        }
    }

    /// <summary>The assignments in <paramref name="lines"/>; malformed lines are skipped, as dotenv
    /// tools do, so a stray line does not break every command.</summary>
    public static IEnumerable<KeyValuePair<string, string>> Parse(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            var text = line.Trim();
            if (text.Length == 0 || text[0] == '#')
                continue;

            if (text.StartsWith("export ", StringComparison.Ordinal))
                text = text["export ".Length..].TrimStart();

            var separator = text.IndexOf('=');
            if (separator <= 0)
                continue;

            var key = text[..separator].Trim();
            var value = text[(separator + 1)..].Trim();
            if (value.Length >= 2 && value[0] is '"' or '\'' && value[^1] == value[0])
                value = value[1..^1];

            if (key.Length > 0)
                yield return new KeyValuePair<string, string>(key, value);
        }
    }
}

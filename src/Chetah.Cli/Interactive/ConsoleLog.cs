using System.Text;
using Spectre.Console;

namespace Chetah.Cli.Interactive;

/// <summary>Forwards the runner's plain-text log to a Spectre console one line at a time, coloring
/// lines by their meaning. The text itself is never changed, so a console without color support
/// (redirected output, <c>NO_COLOR</c>) shows exactly what the migration runner prints.</summary>
internal sealed class ConsoleLog(IAnsiConsole console) : TextWriter
{
    private readonly StringBuilder _line = new();

    public override Encoding Encoding => Encoding.UTF8;

    public override void Write(char value)
    {
        if (value == '\r')
            return;

        if (value != '\n')
        {
            _line.Append(value);
            return;
        }

        WriteLine(console, _line.ToString());
        _line.Clear();
    }

    public override void Flush()
    {
        if (_line.Length == 0)
            return;

        console.Write(new Text(_line.ToString()));
        _line.Clear();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            Flush();
        base.Dispose(disposing);
    }

    /// <summary>One log line with the style its prefix implies.</summary>
    public static void WriteLine(IAnsiConsole console, string line) =>
        console.Write(new Text(line + Environment.NewLine, StyleOf(line)));

    public static Style StyleOf(string line)
    {
        var text = line.TrimStart();
        if (text.StartsWith("-- destructive", StringComparison.Ordinal) || text.StartsWith("warning:", StringComparison.Ordinal))
            return new Style(Color.Yellow);
        if (text.StartsWith("-- refused", StringComparison.Ordinal)
            || text.StartsWith("Refusing", StringComparison.Ordinal)
            || text.StartsWith("Aborted", StringComparison.Ordinal)
            || text.StartsWith("Canceled", StringComparison.Ordinal)
            || text.Contains(" failed and ", StringComparison.Ordinal)
            || text.Contains("rolled back", StringComparison.Ordinal))
            return new Style(Color.Red);
        if (text.StartsWith("Applied", StringComparison.Ordinal)
            || text.StartsWith("Repaired", StringComparison.Ordinal)
            || text.StartsWith("No changes", StringComparison.Ordinal)
            || text.StartsWith("Schema is in sync", StringComparison.Ordinal))
            return new Style(Color.Green);
        if (text.StartsWith("-- ", StringComparison.Ordinal))
            return new Style(Color.Grey);
        return Style.Plain;
    }
}

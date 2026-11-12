using Chetah.Cli.Services;
using Chetah.Db;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace Chetah.Cli.Interactive;

/// <summary>Migration prompts answered by a person at a terminal. Shared by the TUI and by CLI
/// commands run interactively. Destructive changes still require typing <c>yes</c>: a highlighted
/// default in a menu is too easy to accept by accident.</summary>
internal static class SpectrePrompts
{
    /// <param name="cancellationToken">Ctrl+C cancels a waiting prompt; the run ends as canceled.</param>
    public static MigrationPrompts Create(IAnsiConsole console, CancellationToken cancellationToken) => new(
        (log, statements) =>
        {
            log.Flush();
            console.Write(Plan(statements.Where(statement => statement.Destructive).ToArray(), "Destructive changes"));
            return TypedYes(console, "Type [red]yes[/] to apply these destructive changes:", cancellationToken);
        },
        (log, id, error) =>
        {
            log.Flush();
            console.WriteLine();
            console.MarkupLineInterpolated($"[yellow]Migration {id} previously failed and was rolled back:[/]");
            console.MarkupLineInterpolated($"  [grey]{error}[/]");
            var choice = new SelectionPrompt<string>()
                .Title("How would you like to proceed?")
                .AddChoices(Retry, Repair, Cancel);
            return Wait(choice.ShowAsync(console, cancellationToken)) switch
            {
                Retry => PendingMigrationAction.Retry,
                Repair => PendingMigrationAction.Repair,
                _ => PendingMigrationAction.Cancel,
            };
        },
        (log, id) =>
        {
            log.Flush();
            return TypedYes(console, $"Replace [bold]{Markup.Escape(id)}[/] with these statements and apply it? Type [red]yes[/]:", cancellationToken);
        });

    private const string Retry = "Retry the original migration";
    private const string Repair = "Repair using the current schema";
    private const string Cancel = "Cancel";

    /// <summary>A plan as a summary line and one bordered block per statement, colored by effect, so
    /// the SQL keeps its own line breaks instead of wrapping inside a table cell. Used for previews and
    /// confirmations.</summary>
    public static IRenderable Plan(IReadOnlyList<PlannedStatement> statements, string title)
    {
        var refused = statements.Count(statement => statement.Refusal is not null);
        var destructive = statements.Count(statement => statement.Refusal is null && statement.Destructive);
        var safe = statements.Count - refused - destructive;

        var rows = new List<IRenderable>
        {
            new Markup(
                $"[bold]{Markup.Escape(title)}[/]  [grey]{statements.Count} statement(s):[/] "
                + $"[green]{safe} safe[/] [grey]·[/] [yellow]{destructive} destructive[/] [grey]·[/] [red]{refused} refused[/]"),
        };

        for (var index = 0; index < statements.Count; index++)
        {
            var statement = statements[index];
            var (color, label, note) = statement.Refusal is not null
                ? (Color.Red, "refused", statement.Refusal)
                : statement.Destructive
                    ? (Color.Yellow, "destructive", statement.Reason)
                    : (Color.Green, "safe", null);

            IRenderable body = note is null
                ? new Text(statement.Sql + ";")
                : new Rows(new Text(statement.Sql + ";"), new Text(note, new Style(color)));
            rows.Add(new Panel(body)
                .Header($" {index + 1} · {label} ")
                .BorderColor(color)
                .RoundedBorder()
                .Expand());
        }

        return new Rows(rows);
    }

    private static bool TypedYes(IAnsiConsole console, string question, CancellationToken cancellationToken)
    {
        var prompt = new TextPrompt<string>(question).AllowEmpty();
        var answer = Wait(prompt.ShowAsync(console, cancellationToken));
        return string.Equals(answer.Trim(), "yes", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The runner's callbacks are synchronous; a prompt blocks the run until it is answered,
    /// which is what a confirmation means.</summary>
    private static T Wait<T>(Task<T> task) => task.GetAwaiter().GetResult();
}

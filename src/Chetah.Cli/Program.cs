using Chetah.Cli.Commands;
using Chetah.Cli.Interactive;
using Chetah.Cli.Tui;
using Spectre.Console;

namespace Chetah.Cli;

/// <summary><c>chetah</c> with no arguments on an interactive terminal opens the TUI; anything else
/// is the scriptable CLI. Both run the same services.</summary>
public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cancellation = new CancellationTokenSource();

        // The first Ctrl+C asks the run to stop cleanly (an open transaction rolls back); a second
        // one terminates the process as usual.
        Console.CancelKeyPress += (_, eventArgs) =>
        {
            if (cancellation.IsCancellationRequested)
                return;
            eventArgs.Cancel = true;
            cancellation.Cancel();
        };

        if (args.Length == 0 && Terminal.IsInteractive)
            return await TuiApp.RunAsync(AnsiConsole.Console, cancellation.Token);

        return await CliApp.RunAsync(args, Console.Out, Console.Error, Terminal.IsInteractive, cancellation.Token);
    }
}

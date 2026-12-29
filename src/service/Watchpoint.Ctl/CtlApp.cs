namespace Watchpoint.Ctl;

/// <summary>The exit codes of <c>wpctl</c> (spec DEP §10).</summary>
internal static class ExitCodes
{
    public const int Ok = 0;
    public const int Error = 1;
    public const int Usage = 2;
    public const int Temporary = 75;
}

/// <summary>Why a command ends without its work done: the text is for whoever typed it.</summary>
internal sealed class CtlException(string message, int exitCode = ExitCodes.Error) : Exception(message)
{
    public int ExitCode { get; } = exitCode;
}

/// <summary>Where a command writes, and how it asks for what must not be shown.</summary>
/// <param name="Out">What it does.</param>
/// <param name="Error">What went wrong.</param>
/// <param name="AskSecret">Asks for a secret; reads a line of a redirected input.</param>
internal sealed record CtlConsole(TextWriter Out, TextWriter Error, Func<string, string?> AskSecret)
{
    /// <summary>Asks at the terminal without showing what is typed.</summary>
    public static string? AskHidden(string question)
    {
        if (Console.IsInputRedirected)
        {
            return Console.In.ReadLine();
        }

        Console.Error.Write(question);
        var text = new System.Text.StringBuilder();
        while (true)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.Error.WriteLine();
                return text.ToString();
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                text.Length = Math.Max(0, text.Length - 1);
            }
            else if (!char.IsControl(key.KeyChar))
            {
                text.Append(key.KeyChar);
            }
        }
    }
}

/// <summary>The command line of <c>wpctl</c>.</summary>
internal static class CtlApp
{
    private const string Usage = """
        wpctl cluster join <https://address[:port]> [options]   make this new node a member of a cluster
        wpctl cluster join --continue [options]                 finish a join that was cut off or could not reach something

          --token-file <file>    read the join token from a file (default: it is asked for, or read from the input)
          --without-witness      accept two nodes without a third or a witness: with one stopped, the system hardly works
          --address <name|ip>    another name or address of this node, for its certificates; can be repeated
          --config <file>        the settings of this node (default: watchpoint.json in the data folder)

        A token is made on a node of the cluster, is valid for 15 minutes and works once. Never put it on the command line.
        """;

    public static async Task<int> RunAsync(IReadOnlyList<string> args, CtlConsole console, CancellationToken ct)
    {
        try
        {
            if (args.ToArray() is not ["cluster", "join", .. var rest])
            {
                await console.Error.WriteLineAsync(Usage).ConfigureAwait(false);
                return args.Count == 1 && (args[0] is "--help" or "help") ? ExitCodes.Ok : ExitCodes.Usage;
            }

            var options = JoinOptions.Parse(rest);
            await new NodeJoin(options, console).RunAsync(ct).ConfigureAwait(false);
            return ExitCodes.Ok;
        }
        catch (CtlException ex)
        {
            await console.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ex.ExitCode;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await console.Error.WriteLineAsync("Stopped.").ConfigureAwait(false);
            return ExitCodes.Error;
        }
        catch (UnauthorizedAccessException ex)
        {
            await console.Error.WriteLineAsync("Not permitted: " + ex.Message + " Run it as administrator or root.").ConfigureAwait(false);
            return 3;
        }
        catch (IOException ex)
        {
            await console.Error.WriteLineAsync(ex.Message).ConfigureAwait(false);
            return ExitCodes.Error;
        }
    }
}

namespace Watchpoint.Video.Contracts;

/// <summary>How the media gateway is started.</summary>
/// <param name="Executable">The program.</param>
/// <param name="Arguments">Its arguments.</param>
/// <param name="WorkingDirectory">Its folder.</param>
/// <param name="HideAddresses">What each line it writes goes through before it is logged.</param>
public sealed record GatewayProgram(string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory, Func<string, string> HideAddresses);

/// <summary>Runs the program of the media gateway and starts it again when it ends (spec VID §4). The host does it with its supervisor.</summary>
public interface IGatewayProcess
{
    /// <summary>Raised when the program ended or is being ended; it is started again.</summary>
    event Action? Ended;

    /// <summary>Starts the program and keeps it running.</summary>
    /// <param name="program">The program.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task that ends when it was started.</returns>
    Task StartAsync(GatewayProgram program, CancellationToken ct);

    /// <summary>Ends the program and starts it again.</summary>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task that ends when it was started again.</returns>
    Task RestartAsync(CancellationToken ct);
}

using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace Watchpoint.IntegrationHost;

/// <summary>
/// Ends an isolated host whose node is gone without a word (killed, crashed; IHO §6.2). The node holds the other end of the host's
/// standard input and never writes to it: the system closes it with the node, and the read here ends. Everything happens on a
/// thread of its own, because a connector may have taken every thread of the pool.
/// </summary>
internal static partial class NodeLifeline
{
    /// <summary>What the connectors have to stop; the next node may already be starting the same connections.</summary>
    private static readonly TimeSpan _grace = TimeSpan.FromSeconds(10);

    /// <summary>Watches until the process ends.</summary>
    /// <param name="input">The standard input.</param>
    /// <param name="stop">Cancelled when the node is gone.</param>
    /// <param name="logger">The logger.</param>
    public static void Watch(Stream input, CancellationTokenSource stop, ILogger logger) => new Thread(() =>
    {
        WaitForEnd(input);
        _ = stop.CancelAsync();
        LogNodeGone(logger, _grace);
        Thread.Sleep(_grace);

        // Not Environment.Exit: nothing a connector left behind can keep the process.
        using var self = Process.GetCurrentProcess();
        self.Kill();
    })
    { IsBackground = true, Name = "node lifeline" }.Start();

    private static void WaitForEnd(Stream input)
    {
        try
        {
            Span<byte> ignored = stackalloc byte[64];
            while (input.Read(ignored) > 0)
            {
            }
        }
        catch (IOException)
        {
            // Closed: the same.
        }
    }

    [LoggerMessage(11, LogLevel.Warning, "The node is gone; the host ends within {Grace}")]
    private static partial void LogNodeGone(ILogger logger, TimeSpan grace);
}

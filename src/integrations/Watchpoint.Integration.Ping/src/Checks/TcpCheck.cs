using System.Diagnostics;
using System.Net.Sockets;

namespace Watchpoint.Integration.Ping.Checks;

/// <summary>TCP connect check: connected within the timeout, then closed gracefully (spec C-PING §6.3, PING-U-008).</summary>
internal sealed class TcpCheck(Func<string, int, CancellationToken, ValueTask>? connect = null) : ITargetCheck
{
    public const string RefusedError = "refused";
    public const string TimeoutError = "timeout";
    public const string DnsError = "dns";
    public const string UnreachableError = "unreachable";

    private readonly Func<string, int, CancellationToken, ValueTask> _connect = connect ?? ConnectAsync;

    public async ValueTask<CheckResult> RunAsync(PingTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var start = Stopwatch.GetTimestamp();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(target.Timeout);
        try
        {
            await _connect(target.Address, target.Port ?? 0, cts.Token).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            return new CheckResult(true, elapsed, null, null, null, null, null, elapsed);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return CheckResult.Failed(TimeoutError, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
        catch (SocketException ex)
        {
            return CheckResult.Failed(Classify(ex.SocketErrorCode), Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }
    }

    /// <summary>Maps a socket error to the error code reported in <c>lastError</c> and logs.</summary>
    public static string Classify(SocketError error) => error switch
    {
        SocketError.ConnectionRefused => RefusedError,
        SocketError.TimedOut => TimeoutError,
        SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain => DnsError,
        _ => UnreachableError,
    };

    private static async ValueTask ConnectAsync(string host, int port, CancellationToken ct)
    {
        using var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(host, port, ct).ConfigureAwait(false);

        // Graceful close (FIN, not RST) so the supervised service does not log an abort.
        try
        {
            socket.Shutdown(SocketShutdown.Both);
        }
        catch (SocketException)
        {
            // The peer already closed; nothing to shut down.
        }
    }
}

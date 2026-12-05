using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace Watchpoint.Integration.Ping.Checks;

/// <summary>The reply of one ICMP echo.</summary>
/// <param name="Success">Whether a reply came back.</param>
/// <param name="RoundTripMs">The round-trip time in ms when it did.</param>
/// <param name="NotPermitted">Whether the platform refused to send ICMP at all.</param>
/// <param name="TtlExpired">Whether a router answered that the TTL expired (traceroute).</param>
/// <param name="From">The address that answered, when known.</param>
internal readonly record struct EchoReply(bool Success, double RoundTripMs, bool NotPermitted = false, bool TtlExpired = false, IPAddress? From = null);

/// <summary>Sends one ICMP echo.</summary>
internal interface IEchoSender
{
    /// <summary>Sends one echo (32-byte payload), optionally TTL-limited.</summary>
    ValueTask<EchoReply> SendAsync(IPAddress address, TimeSpan timeout, int? ttl, CancellationToken ct);
}

/// <summary>Resolves host names.</summary>
internal interface IHostResolver
{
    /// <summary>Resolves a host name to its addresses; throws <see cref="SocketException"/> when it does not resolve.</summary>
    ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken ct);
}

/// <summary>The BCL resolver.</summary>
internal sealed class DnsResolver : IHostResolver
{
    public static DnsResolver Instance { get; } = new();

    public async ValueTask<IPAddress[]> ResolveAsync(string host, CancellationToken ct) =>
        await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
}

/// <summary>The BCL <see cref="System.Net.NetworkInformation.Ping"/> sender (unprivileged ICMP socket or the ping utility).</summary>
internal sealed class SystemEchoSender : IEchoSender
{
    public static SystemEchoSender Instance { get; } = new();

    public async ValueTask<EchoReply> SendAsync(IPAddress address, TimeSpan timeout, int? ttl, CancellationToken ct)
    {
        using var ping = new System.Net.NetworkInformation.Ping();
        try
        {
            var options = ttl is { } hops ? new PingOptions(hops, true) : null;
            // No custom buffer: the BCL default is the 32-byte payload, and the ping-utility fallback (unprivileged Linux) refuses custom ones.
            var reply = await ping.SendPingAsync(address, timeout, null, options, ct).ConfigureAwait(false);
            return reply.Status switch
            {
                IPStatus.Success => new EchoReply(true, reply.RoundtripTime, From: reply.Address),
                IPStatus.TtlExpired or IPStatus.TimeExceeded => new EchoReply(false, reply.RoundtripTime, TtlExpired: true, From: reply.Address),
                _ => new EchoReply(false, 0),
            };
        }
        catch (PingException ex) when (ex.InnerException is SocketException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or PlatformNotSupportedException)
        {
            return new EchoReply(false, 0, NotPermitted: true);
        }
        catch (PlatformNotSupportedException)
        {
            return new EchoReply(false, 0, NotPermitted: true);
        }
    }
}

/// <summary>ICMP echo check: <c>samples</c> echos 200 ms apart, DNS resolved once per round (spec C-PING §6.3, PING-U-007).</summary>
internal sealed class IcmpCheck(IEchoSender sender, IHostResolver resolver, TimeProvider time, TimeSpan spacing) : ITargetCheck
{
    public const string NotPermittedError = "icmp_not_permitted";
    public const string DnsError = "dns";
    public const string TimeoutError = "timeout";

    public static readonly TimeSpan DefaultSpacing = TimeSpan.FromMilliseconds(200);

    public async ValueTask<CheckResult> RunAsync(PingTarget target, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        var start = Stopwatch.GetTimestamp();
        var address = await ResolveAsync(target.Address, target.Timeout, ct).ConfigureAwait(false);
        if (address is null)
        {
            return CheckResult.Failed(DnsError, Elapsed(start), 100);
        }

        var replies = new List<double>(target.Samples);
        for (var i = 0; i < target.Samples; i++)
        {
            if (i > 0 && spacing > TimeSpan.Zero)
            {
                await Task.Delay(spacing, time, ct).ConfigureAwait(false);
            }

            var reply = await sender.SendAsync(address, target.Timeout, null, ct).ConfigureAwait(false);
            if (reply.NotPermitted)
            {
                return CheckResult.Failed(NotPermittedError, Elapsed(start));
            }

            if (reply.Success)
            {
                replies.Add(reply.RoundTripMs);
            }
        }

        return Aggregate(target.Samples, replies, Elapsed(start));
    }

    /// <summary>Aggregates the replies of a round: RTT is the median of the replies, loss is lost / samples × 100.</summary>
    public static CheckResult Aggregate(int samples, IReadOnlyList<double> replies, double elapsedMs)
    {
        ArgumentNullException.ThrowIfNull(replies);
        var loss = samples == 0 ? 100 : Math.Round((samples - replies.Count) * 100.0 / samples, 1);
        if (replies.Count == 0)
        {
            return CheckResult.Failed(TimeoutError, elapsedMs, loss);
        }

        var sorted = replies.Order().ToArray();
        var mid = sorted.Length / 2;
        var median = sorted.Length % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
        return new CheckResult(true, median, loss, null, null, null, null, elapsedMs);
    }

    /// <summary>Whether this host may send ICMP at all (an echo to the loopback address).</summary>
    public async ValueTask<bool> PermittedAsync(CancellationToken ct) =>
        !(await sender.SendAsync(IPAddress.Loopback, TimeSpan.FromSeconds(1), null, ct).ConfigureAwait(false)).NotPermitted;

    /// <summary>Resolves an address to all its addresses; empty when it does not resolve in time.</summary>
    public async ValueTask<IReadOnlyList<IPAddress>> ResolveAllAsync(string address, TimeSpan timeout, CancellationToken ct)
    {
        if (IPAddress.TryParse(address, out var ip))
        {
            return [ip];
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return await resolver.ResolveAsync(address, cts.Token).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return [];
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return [];
        }
    }

    /// <summary>Resolves an address once (an IP literal is returned as is); null when it does not resolve in time.</summary>
    public async ValueTask<IPAddress?> ResolveAsync(string address, TimeSpan timeout, CancellationToken ct)
    {
        if (IPAddress.TryParse(address, out var ip))
        {
            return ip;
        }

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            var addresses = await resolver.ResolveAsync(address, cts.Token).ConfigureAwait(false);
            return addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork) ?? addresses.FirstOrDefault();
        }
        catch (SocketException)
        {
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    private static double Elapsed(long start) => Stopwatch.GetElapsedTime(start).TotalMilliseconds;
}

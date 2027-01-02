using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace Watchpoint.PushRelay.Requests;

/// <summary>
/// How much one may ask in a minute (spec PSH §3.2). A site is counted by its signature and not by its address: behind a proxy that nobody
/// named, all sites have the same one, and an alarm at one of them must not wait for the others.
/// </summary>
internal sealed partial class RequestLimits(IOptions<RelayOptions> options, ILogger<RequestLimits> logger) : IDisposable
{
    private readonly PartitionedRateLimiter<Guid> _sites = PartitionedRateLimiter.Create<Guid, Guid>(site => PerMinute(site, options.Value.RequestsPerMinute));
    private readonly PartitionedRateLimiter<HttpContext> _registrations = PartitionedRateLimiter.Create<HttpContext, string>(http => PerMinute(Address(http), options.Value.RegistrationsPerMinute));
    private readonly PartitionedRateLimiter<HttpContext> _refused = PartitionedRateLimiter.Create<HttpContext, string>(http => PerMinute(Address(http), options.Value.RequestsPerMinute));
    private int _warned;

    public bool MayRegister(HttpContext http) => Take(_registrations, http, 1);

    /// <summary>Whether a site has not asked too much. Its signature must be right already.</summary>
    public bool MayAsk(Guid site) => Take(_sites, site, 1);

    /// <summary>Counts a request without a right signature.</summary>
    public void Refused(HttpContext http) => Take(_refused, http, 1);

    /// <summary>Whether so many wrong requests came from the address that no more is looked at. An address that may be the one of a proxy says nothing.</summary>
    public bool IsClosed(HttpContext http) => !IsBehindUnknownProxy(http) && !Take(_refused, http, 0);

    public void Dispose()
    {
        _sites.Dispose();
        _registrations.Dispose();
        _refused.Dispose();
    }

    private bool IsBehindUnknownProxy(HttpContext http)
    {
        if (options.Value.KnownProxies.Length > 0 || !http.Request.Headers.ContainsKey("X-Forwarded-For"))
        {
            return false;
        }

        if (Interlocked.Exchange(ref _warned, 1) == 0)
        {
            LogUnknownProxy();
        }

        return true;
    }

    private static bool Take<T>(PartitionedRateLimiter<T> limiter, T who, int permits)
    {
        using var lease = limiter.AttemptAcquire(who, permits);
        return lease.IsAcquired;
    }

    private static RateLimitPartition<T> PerMinute<T>(T key, int permits) =>
        RateLimitPartition.GetSlidingWindowLimiter(key, _ => new SlidingWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6 });

    // One home or office has a whole /64 of IPv6 addresses, so that counts as one.
    private static string Address(HttpContext http)
    {
        var from = http.Connection.RemoteIpAddress ?? IPAddress.None;
        from = from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from;
        return from.AddressFamily == AddressFamily.InterNetworkV6 ? Convert.ToHexString(from.GetAddressBytes().AsSpan(0, 8)) : from.ToString();
    }

    [LoggerMessage(6111, LogLevel.Warning, "Requests come through a proxy that PushRelay:KnownProxies does not name: all senders seem to have one address, and share the limit of registrations")]
    private partial void LogUnknownProxy();
}

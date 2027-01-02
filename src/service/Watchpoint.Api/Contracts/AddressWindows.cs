using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Watchpoint.Api.Contracts;

/// <summary>
/// Limits what one address may ask of an endpoint that needs no sign-in, in fixed windows of one minute. It remembers a fixed number of addresses at most.
/// </summary>
/// <param name="perMinute">The requests of one address in a minute.</param>
/// <param name="time">The clock.</param>
public sealed class AddressWindows(int perMinute, TimeProvider time)
{
    /// <summary>The most addresses that are remembered.</summary>
    public const int MaxAddresses = 10_000;

    private static readonly TimeSpan _length = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<string, Window> _windows = new(StringComparer.Ordinal);
    private long _cleaned;

    /// <summary>Gets how many addresses are remembered.</summary>
    public int Count => _windows.Count;

    /// <summary>One subscriber, one count: with IPv6 that is a /64, not an address.</summary>
    /// <param name="client">The address; <see langword="null"/> when it is not known.</param>
    /// <returns>What to count by.</returns>
    public static string NameOf(IPAddress? client)
    {
        if (client is null)
        {
            return "unknown";
        }

        if (client.IsIPv4MappedToIPv6)
        {
            return client.MapToIPv4().ToString();
        }

        if (client.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return client.ToString();
        }

        var bytes = client.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    /// <summary>Counts a request.</summary>
    /// <param name="address">Who asks, from <see cref="NameOf"/>.</param>
    /// <param name="retryAfter">When the next window begins.</param>
    /// <returns>Whether it is within the limit.</returns>
    public bool Admit(string address, out TimeSpan retryAfter)
    {
        var now = time.GetUtcNow();
        if (_windows.Count >= MaxAddresses && !_windows.ContainsKey(address))
        {
            // Full. It is looked through once a minute at most; until there is room, the addresses that are new share one count.
            var last = Interlocked.Read(ref _cleaned);
            if (now.UtcTicks - last < _length.Ticks || Interlocked.CompareExchange(ref _cleaned, now.UtcTicks, last) != last)
            {
                return Add("others", now, out retryAfter);
            }

            foreach (var stale in _windows.Where(w => now - w.Value.Start >= _length).Select(w => w.Key).ToList())
            {
                _windows.TryRemove(stale, out _);
            }
        }

        return Add(_windows.Count >= MaxAddresses ? "others" : address, now, out retryAfter);
    }

    private bool Add(string address, DateTimeOffset now, out TimeSpan retryAfter)
    {
        var window = _windows.GetOrAdd(address, _ => new Window(now));
        lock (window)
        {
            if (now - window.Start >= _length)
            {
                window.Start = now;
                window.Count = 0;
            }

            retryAfter = window.Start + _length - now;
            return ++window.Count <= perMinute;
        }
    }

    private sealed class Window(DateTimeOffset start)
    {
        public DateTimeOffset Start { get; set; } = start;

        public int Count { get; set; }
    }
}

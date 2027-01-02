using System.Collections.Concurrent;
using System.Net;

namespace Watchpoint.Federation.Internal.Pairing;

/// <summary>Counts the requests of each address in windows of one minute.</summary>
internal sealed class RequestWindows(int perMinute, TimeProvider time)
{
    private const int MaxTracked = 10_000;
    private static readonly TimeSpan _length = TimeSpan.FromMinutes(1);
    private readonly ConcurrentDictionary<string, (DateTimeOffset Start, int Count)> _windows = new(StringComparer.Ordinal);

    public static string NameOf(IPAddress? client) => client is null ? "unknown" : (client.IsIPv4MappedToIPv6 ? client.MapToIPv4() : client).ToString();

    /// <summary>Counts a request; returns the seconds to wait when it is one too many.</summary>
    public int? Refuse(string address)
    {
        var now = time.GetUtcNow();
        if (_windows.Count > MaxTracked)
        {
            foreach (var (stale, _) in _windows.Where(w => now - w.Value.Start >= _length))
            {
                _windows.TryRemove(stale, out _);
            }
        }

        var window = _windows.AddOrUpdate(address, _ => (now, 1), (_, w) => now - w.Start >= _length ? (now, 1) : (w.Start, w.Count + 1));
        return window.Count <= perMinute ? null : (int)Math.Ceiling((window.Start + _length - now).TotalSeconds);
    }
}

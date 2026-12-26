using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Video.Contracts;

namespace Watchpoint.Video.Internal.Streams;

/// <summary>What a ticket is for.</summary>
/// <param name="Stream">The stream, or <see langword="null"/> to move the camera.</param>
/// <param name="Camera">The camera.</param>
/// <param name="Requester">Who may use it.</param>
/// <param name="Until">When the session is over at the latest (spec IDN §6.3).</param>
internal sealed record TicketGrant(LiveStream? Stream, DeviceId Camera, VideoRequester Requester, DateTimeOffset Until);

/// <summary>
/// The tickets of this node (spec VID §6): 256 random bits, good once, for one stream, one session and one address, for 30 s. Only a hash is kept. The node
/// that gave a ticket is the only one that knows it, so it cannot be used twice.
/// </summary>
internal sealed class Tickets(TimeProvider time)
{
    public static readonly TimeSpan Life = TimeSpan.FromSeconds(30);

    /// <summary>How long a ticket that was not used is still called expired and not unknown.</summary>
    private static readonly TimeSpan _remembered = TimeSpan.FromMinutes(5);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, (TicketGrant Grant, DateTimeOffset ExpiresAt)> _open = new(StringComparer.Ordinal);

    public (string Ticket, DateTimeOffset ExpiresAt) Issue(TicketGrant grant)
    {
        var ticket = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var now = time.GetUtcNow();
        lock (_lock)
        {
            foreach (var old in _open.Where(t => now - t.Value.ExpiresAt > _remembered).Select(t => t.Key).ToList())
            {
                _open.Remove(old);
            }

            _open[Hash(ticket)] = (grant, now + Life);
        }

        return (ticket, now + Life);
    }

    /// <summary>Uses a ticket up, also when it turns out not to be good.</summary>
    /// <param name="ticket">The ticket.</param>
    /// <param name="address">The address of the client.</param>
    /// <param name="forStream">Whether it is used to watch, or to move a camera.</param>
    /// <returns>What it is for.</returns>
    public Result<TicketGrant> Redeem(string? ticket, string address, bool forStream = true)
    {
        if (ticket is not { Length: 43 })
        {
            return VideoErrors.TicketInvalidError();
        }

        lock (_lock)
        {
            return !_open.Remove(Hash(ticket), out var found) || found.Grant.Requester.Address != address || found.Grant.Stream is not null != forStream ? VideoErrors.TicketInvalidError()
                : time.GetUtcNow() >= found.ExpiresAt ? VideoErrors.TicketExpiredError()
                : found.Grant;
        }
    }

    /// <summary>The tickets of a person that can still be used.</summary>
    /// <param name="user">The person.</param>
    /// <param name="forStream">Those to watch, or those to move a camera.</param>
    /// <returns>How many.</returns>
    public int OpenFor(UserId user, bool forStream = true)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            return _open.Values.Count(t => t.Grant.Requester.User == user && t.Grant.Stream is not null == forStream && now < t.ExpiresAt);
        }
    }

    /// <summary>Whether somebody can still open a stream.</summary>
    /// <param name="stream">The stream.</param>
    /// <returns>Whether that is so.</returns>
    public bool IsWaitedFor(LiveStream stream)
    {
        var now = time.GetUtcNow();
        lock (_lock)
        {
            return _open.Values.Any(t => t.Grant.Stream == stream && now < t.ExpiresAt);
        }
    }

    private static string Hash(string ticket) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(ticket)));
}

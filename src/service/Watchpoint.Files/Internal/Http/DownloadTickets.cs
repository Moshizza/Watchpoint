using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Watchpoint.Api.Contracts;
using Watchpoint.Files.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Files.Internal.Http;

/// <summary>What a download ticket is for.</summary>
/// <param name="File">The file.</param>
/// <param name="User">Who asked for it, with their session.</param>
/// <param name="Address">The network address they asked from.</param>
internal sealed record DownloadGrant(FileId File, ICurrentUser User, string? Address);

/// <summary>
/// The download tickets of this node (spec FIL §6.6), for a browser that writes a large file to the disk by itself and cannot send a token: 256 random bits
/// that begin one download within 30 s. Only a hash is kept. After a cut the same download goes on, never from the beginning.
/// </summary>
internal sealed class DownloadTickets(TimeProvider time)
{
    private readonly TimeProvider _time = time;
    public static readonly TimeSpan Life = TimeSpan.FromSeconds(30);

    /// <summary>How long after its last byte a download can go on.</summary>
    public static readonly TimeSpan Rest = TimeSpan.FromMinutes(10);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _open = new(StringComparer.Ordinal);

    /// <summary>The most a person has at a time. The oldest that sends nothing makes room for a new one.</summary>
    public const int MaxPerUser = 20;

    public Result<(string Ticket, DateTimeOffset ExpiresAt)> Issue(DownloadGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        var ticket = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            foreach (var old in _open.Where(t => t.Value.Sending == 0 && now >= t.Value.Until + Rest).Select(t => t.Key).ToList())
            {
                _open.Remove(old);
            }

            var own = _open.Where(t => t.Value.Grant.User.UserId == grant.User.UserId).ToList();
            if (own.Count >= MaxPerUser)
            {
                var idle = own.Where(t => t.Value.Sending == 0).OrderBy(t => t.Value.Until).Select(t => t.Key).FirstOrDefault();
                if (idle is null)
                {
                    return Error.Unprocessable(FileErrors.DownloadTooMany, ("max", MaxPerUser));
                }

                _open.Remove(idle);
            }

            _open[Hash(ticket)] = new Entry(grant) { Until = now + Life };
        }

        return (ticket, now + Life);
    }

    /// <summary>Begins the download of a ticket, or goes on with it. The use has to be disposed when nothing is sent any more.</summary>
    /// <param name="ticket">The ticket.</param>
    /// <param name="file">The file that is asked for.</param>
    /// <param name="address">The address of the client.</param>
    /// <param name="goesOn">Whether only a later part of the file is asked for.</param>
    /// <returns>What it is for.</returns>
    public Result<Lease> Use(string ticket, FileId file, string? address, bool goesOn)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        lock (_lock)
        {
            if (ticket.Length != 43 || !_open.TryGetValue(Hash(ticket), out var entry) || entry.Grant.File != file || entry.Grant.Address != address
                || (entry.Begun && !goesOn))
            {
                return Error.Forbidden(FileErrors.InvalidSignature);
            }

            if (entry.Sending == 0 && _time.GetUtcNow() >= entry.Until)
            {
                return Error.Forbidden(FileErrors.UrlExpired);
            }

            var begins = !entry.Begun;
            entry.Begun = true;
            entry.Sending++;
            return new Lease(this, entry, begins);
        }
    }

    /// <summary>One request with a ticket. One that sent nothing, because it was refused, does not use the ticket up and does not make it last longer.</summary>
    internal sealed class Lease(DownloadTickets tickets, Entry entry, bool begins) : IDisposable
    {
        private bool _sent;
        private bool _ended;

        public DownloadGrant Grant => entry.Grant;

        /// <summary>Bytes are about to be sent.</summary>
        public void Sent() => _sent = true;

        public void Dispose()
        {
            lock (tickets._lock)
            {
                if (_ended)
                {
                    return;
                }

                _ended = true;
                entry.Sending--;
                if (_sent)
                {
                    entry.Until = tickets._time.GetUtcNow() + Rest;
                }
                else if (begins)
                {
                    entry.Begun = false;
                }
            }
        }
    }

    private static string Hash(string ticket) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(ticket)));

    internal sealed class Entry(DownloadGrant grant)
    {
        public DownloadGrant Grant => grant;

        /// <summary>Until when it can begin or go on, while nothing is sent.</summary>
        public DateTimeOffset Until { get; set; }

        public bool Begun { get; set; }

        public int Sending { get; set; }
    }
}

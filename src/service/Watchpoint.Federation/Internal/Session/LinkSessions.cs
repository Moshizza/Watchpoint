using System.Collections.Concurrent;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Protocol;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Internal.Session;

/// <summary>A running session with the other site of a link.</summary>
internal sealed class LinkSession(LinkEntry entry, long number, Hello peer, CancellationTokenSource ends)
{
    /// <summary>Who sends faster than the network takes waits here, and nowhere else.</summary>
    private readonly Channel<Envelope> _outgoing = Channel.CreateBounded<Envelope>(new BoundedChannelOptions(64) { SingleReader = true });
    private string? _reason;

    public LinkEntry Entry => entry;

    /// <summary>Gets its number: every write for the link names it.</summary>
    public long Number => number;

    /// <summary>Gets what the other site said first.</summary>
    public Hello Peer => peer;

    /// <summary>Gets a token that is cancelled when it ends.</summary>
    public CancellationToken Ended { get; } = ends.Token;

    public string? Reason => Volatile.Read(ref _reason);

    public ChannelReader<Envelope> Outgoing => _outgoing.Reader;

    public ValueTask SendAsync(Envelope message, CancellationToken ct) => _outgoing.Writer.WriteAsync(message, ct);

    /// <summary>Says that this site is there. When the queue is full, what waits in it says so.</summary>
    public void Beat(DateTimeOffset now) => _outgoing.Writer.TryWrite(new Envelope { Heartbeat = new Heartbeat { Now = now.ToUnixTimeMilliseconds() } });

    /// <summary>Ends it; the first reason counts.</summary>
    public void End(string reason)
    {
        if (Interlocked.CompareExchange(ref _reason, reason, null) is null)
        {
            ends.Cancel();
        }
    }
}

/// <summary>
/// The sessions of this node (spec FED §5), the same for the site that dials and the one that listens. One message at a time is read, so what a site sends
/// too fast waits in its own network buffers; nothing of this site waits for a link.
/// </summary>
internal sealed class LinkSessions(LinkStore links, LinkStates states, LocalSite site, TimeProvider time, ILogger<LinkSessions> logger)
{
    /// <summary>How often each side says that it is there.</summary>
    public static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(10);

    /// <summary>After so long without a word the other side is gone.</summary>
    public static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(30);

    /// <summary>From this difference on the clocks are worth a word.</summary>
    public static readonly TimeSpan ClockTolerance = TimeSpan.FromSeconds(30);

    /// <summary>For the last word.</summary>
    private static readonly TimeSpan _farewell = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<FederationLinkId, LinkSession> _running = new();

    public LinkSession? Find(FederationLinkId link) => _running.GetValueOrDefault(link);

    /// <summary>Ends the sessions that came in over the listener: it closes.</summary>
    public void EndListened()
    {
        foreach (var session in _running.Values.Where(s => !s.Entry.Link.Dials))
        {
            session.End(FedErrors.LinkStoppingCode);
        }
    }

    /// <summary>Runs a session until it ends.</summary>
    /// <param name="entry">The link.</param>
    /// <param name="reader">What the other site sends.</param>
    /// <param name="write">Sends to it.</param>
    /// <param name="dials">Whether this site opened the connection: it speaks first.</param>
    /// <param name="ct">Ends the session: the node that dials gives the link up, or the one that dialled is gone.</param>
    /// <returns>The error code of why it ended, and whether there was a session at all.</returns>
    public async Task<(string Reason, bool Connected)> RunAsync(LinkEntry entry, IAsyncStreamReader<Envelope> reader, Func<Envelope, CancellationToken, Task> write, bool dials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(write);
        var (peer, refusal) = await GreetAsync(entry, reader, write, dials, ct).ConfigureAwait(false);
        if (peer is null)
        {
            return (refusal!, false);
        }

        using var ends = new CancellationTokenSource();
        var session = new LinkSession(entry, await states.BeginAsync(entry.Link.Id, ct).ConfigureAwait(false), peer, ends);
        _running.AddOrUpdate(entry.Link.Id, session, (_, old) =>
        {
            old.End(FedErrors.LinkReplacedCode);
            return session;
        });
        void OnChanged()
        {
            if (Handshake.Refusal(links.Find(entry.Link.Id)?.Link) is { } code)
            {
                session.End(code);
            }
        }

        links.Changed += OnChanged;
        await using var givenUp = ct.Register(() => session.End(Handshake.Refusal(links.Find(entry.Link.Id)?.Link) ?? (dials ? FedErrors.LinkStoppingCode : FedErrors.LinkLostCode)));
        try
        {
            OnChanged();
            Handshake.SitesRefusal(peer.Sites, site, out var sites);
            var clock = ClockOf(peer.Now);
            var (protocol, version) = ((int)Math.Min(peer.Protocol, Handshake.Protocol), Cut(peer.ProductVersion));
            await states.ConnectedAsync(entry.Link.Id, session.Number, version, protocol, clock, sites, ct).ConfigureAwait(false);
            FederationLog.Connected(logger, entry.Link.Id.Value, entry.Link.Peer!.Name, session.Number, version, protocol);
            if (clock.Duration() >= ClockTolerance)
            {
                FederationLog.ClockDiffers(logger, entry.Link.Peer.Name, entry.Link.Id.Value, (int)clock.TotalSeconds);
            }

            await ExchangeAsync(session, reader, write, clock).ConfigureAwait(false);
        }
        finally
        {
            links.Changed -= OnChanged;
            session.End(FedErrors.LinkLostCode);
            _running.TryRemove(new KeyValuePair<FederationLinkId, LinkSession>(entry.Link.Id, session));
        }

        FederationLog.Disconnected(logger, entry.Link.Id.Value, session.Reason!);
        await StoreAsync(entry, () => states.EndedAsync(entry.Link.Id, session.Number, session.Reason!, CancellationToken.None)).ConfigureAwait(false);
        return (session.Reason!, true);
    }

    private async Task<(Hello? Peer, string? Refusal)> GreetAsync(
        LinkEntry entry, IAsyncStreamReader<Envelope> reader, Func<Envelope, CancellationToken, Task> write, bool dials, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(SilenceLimit, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            async Task GreetAsync() =>
                await write(new Envelope { Hello = Handshake.Hello(entry, site, await states.SitesBelowAsync(both.Token).ConfigureAwait(false), time.GetUtcNow()) }, both.Token).ConfigureAwait(false);
            if (dials)
            {
                await GreetAsync().ConfigureAwait(false);
            }

            if (!await reader.MoveNext(both.Token).ConfigureAwait(false))
            {
                return (null, FedErrors.LinkLostCode);
            }

            if (reader.Current is { BodyCase: Envelope.BodyOneofCase.Refused } refused)
            {
                return (null, CodeOf(refused.Refused));
            }

            var hello = reader.Current.Hello;
            if ((hello is null ? FedErrors.ProtocolInvalidCode : Handshake.Refusal(links.Find(entry.Link.Id)?.Link) ?? Handshake.Refusal(hello, entry, site)) is { } code)
            {
                await write(new Envelope { Refused = new Refused { Code = code } }, both.Token).ConfigureAwait(false);
                return (null, code);
            }

            if (!dials)
            {
                await GreetAsync().ConfigureAwait(false);
            }

            return (hello, null);
        }
        catch (Exception ex) when (IsLoss(ex) && !ct.IsCancellationRequested)
        {
            return (null, limit.IsCancellationRequested ? FedErrors.LinkSilentCode : dials ? FedErrors.LinkUnreachableCode : FedErrors.LinkLostCode);
        }
    }

    private async Task ExchangeAsync(LinkSession session, IAsyncStreamReader<Envelope> reader, Func<Envelope, CancellationToken, Task> write, TimeSpan clock)
    {
        // To cancel a read or a write ends the whole call, so that is the last thing done: first this site says why it ends.
        using var cut = new CancellationTokenSource();
        var heard = new Heard(time.GetUtcNow(), clock);
        var read = ReadAsync(session, reader, v => Volatile.Write(ref heard, v), cut.Token);
        var written = WriteAsync(session, write, cut.Token);
        Task[] own = [written, BeatAsync(session, () => Volatile.Read(ref heard)), StoreAsync(session, () => Volatile.Read(ref heard))];
        await Task.WhenAny([read, .. own]).ConfigureAwait(false);
        session.End(FedErrors.LinkLostCode);
        using (var limit = new CancellationTokenSource(_farewell, time))
        {
            try
            {
                await written.WaitAsync(limit.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (!read.IsCompleted && written.IsCompleted)
                {
                    await write(new Envelope { Refused = new Refused { Code = session.Reason } }, limit.Token).ConfigureAwait(false);
                    await read.WaitAsync(limit.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                }
            }
            catch (Exception ex) when (IsLoss(ex))
            {
                // It is gone already.
            }
        }

        await cut.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll([read, .. own]).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        foreach (var failed in own.Append(read).Where(t => t.IsFaulted && !t.Exception.InnerExceptions.All(IsLoss)))
        {
            await failed.ConfigureAwait(false);
        }
    }

    private async Task ReadAsync(LinkSession session, IAsyncStreamReader<Envelope> reader, Action<Heard> heard, CancellationToken cut)
    {
        var clock = ClockOf(session.Peer.Now);
        while (await reader.MoveNext(cut).ConfigureAwait(false))
        {
            var message = reader.Current;
            if (session.Ended.IsCancellationRequested && message.BodyCase != Envelope.BodyOneofCase.Refused)
            {
                continue;
            }

            clock = message.Heartbeat is { } beat ? ClockOf(beat.Now) : clock;
            heard(new Heard(time.GetUtcNow(), clock));
            switch (message.BodyCase)
            {
                case Envelope.BodyOneofCase.Refused:
                    session.End(CodeOf(message.Refused));
                    return;

                case Envelope.BodyOneofCase.Sites when session.Entry.Link.Role == FederationRole.Central:
                    if (Handshake.SitesRefusal(message.Sites.Sites_, site, out var sites) is { } code)
                    {
                        session.End(code);
                        return;
                    }

                    await states.SitesAsync(session.Entry.Link.Id, session.Number, sites, session.Ended).ConfigureAwait(false);
                    break;

                case Envelope.BodyOneofCase.Request when session.Entry.Link.Role == FederationRole.Child:
                    await session.SendAsync(new Envelope { Response = new Response { Id = message.Request.Id, Error = FedErrors.RequestUnsupportedCode } }, session.Ended).ConfigureAwait(false);
                    break;

                default:
                    // A message of a later release, or one that is not for this role.
                    break;
            }
        }
    }

    private static async Task WriteAsync(LinkSession session, Func<Envelope, CancellationToken, Task> write, CancellationToken cut)
    {
        await foreach (var message in session.Outgoing.ReadAllAsync(session.Ended).ConfigureAwait(false))
        {
            await write(message, cut).ConfigureAwait(false);
        }
    }

    private async Task BeatAsync(LinkSession session, Func<Heard> heard)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval, time);
        while (await timer.WaitForNextTickAsync(session.Ended).ConfigureAwait(false))
        {
            if (time.GetUtcNow() - heard().At >= SilenceLimit)
            {
                session.End(FedErrors.LinkSilentCode);
                return;
            }

            session.Beat(time.GetUtcNow());
        }
    }

    /// <summary>Keeps the state of the link in the database, apart from the beat: a slow database must not make this site look dead.</summary>
    private async Task StoreAsync(LinkSession session, Func<Heard> heard)
    {
        var link = session.Entry.Link;
        IReadOnlySet<Guid>? told = null;
        using var timer = new PeriodicTimer(HeartbeatInterval, time);
        do
        {
            var last = heard();
            var newest = true;
            await StoreAsync(session.Entry, async () => newest = await states.SeenAsync(link.Id, session.Number, last.At, last.Clock, session.Ended).ConfigureAwait(false)).ConfigureAwait(false);
            if (!newest)
            {
                // Another node has the link now, or it was deleted.
                session.End(FedErrors.LinkReplacedCode);
                return;
            }

            if (link.Role != FederationRole.Child)
            {
                continue;
            }

            IReadOnlySet<Guid>? below = null;
            await StoreAsync(session.Entry, async () => below = await states.SitesBelowAsync(session.Ended).ConfigureAwait(false)).ConfigureAwait(false);
            if (below is not null && (told is null || !below.SetEquals(told)))
            {
                var changed = new Sites();
                changed.Sites_.AddRange(below.Select(s => s.ToString("D")));
                await session.SendAsync(new Envelope { Sites = changed }, session.Ended).ConfigureAwait(false);
                told = below;
            }
        }
        while (await timer.WaitForNextTickAsync(session.Ended).ConfigureAwait(false));
    }

    /// <summary>A database that is away does not end a link.</summary>
    private async Task StoreAsync(LinkEntry entry, Func<Task> write)
    {
        try
        {
            await write().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // Whatever the database says: the next beat writes again.
        catch (Exception ex) when (ex is not OperationCanceledException)
#pragma warning restore CA1031
        {
            FederationLog.StateNotStored(logger, ex, entry.Link.Id.Value);
        }
    }

    private TimeSpan ClockOf(long now) => TimeSpan.FromMilliseconds(Math.Clamp(now, 0, 253_402_300_799_999) - time.GetUtcNow().ToUnixTimeMilliseconds());

    /// <summary>A code of the other site is shown to people here: only what looks like one.</summary>
    private static string CodeOf(Refused refused) =>
        refused.Code is { Length: > 0 and <= 100 } code && code.All(c => char.IsAsciiLetterLower(c) || c is '.' or '_') ? code : FedErrors.ProtocolInvalidCode;

    private static string Cut(string text) => text.Length <= 64 ? text : text[..64];

    private static bool IsLoss(Exception ex) => ex is OperationCanceledException or RpcException or IOException or InvalidOperationException or HttpRequestException;

    /// <summary>When something last came, and how the clock of the other site stood.</summary>
    private sealed record Heard(DateTimeOffset At, TimeSpan Clock);
}

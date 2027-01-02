using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Grpc.Core;
using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Central;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Protocol;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Federation.Internal.Session;

/// <summary>A running session with the other site of a link.</summary>
[SuppressMessage("Design", "CA1001:Types that own disposable fields should be disposable", Justification = "The semaphore makes no wait handle; who still sends when the session has ended must not fail.")]
internal sealed class LinkSession(LinkEntry entry, long number, Hello peer, CancellationTokenSource ends)
{
    /// <summary>So many answers and signs of life can wait for the network. A site that asks for more than it takes is cut off.</summary>
    private const int MaxPosted = 1_000;

    private readonly Channel<(Envelope Message, bool Waited)> _outgoing = Channel.CreateUnbounded<(Envelope, bool)>(new UnboundedChannelOptions { SingleReader = true });
    private readonly SemaphoreSlim _room = new(64);
    private Ending? _ending;
    private int _posted;

    public LinkEntry Entry => entry;

    /// <summary>Gets its number: every write for the link names it.</summary>
    public long Number => number;

    /// <summary>Gets what the other site said first.</summary>
    public Hello Peer => peer;

    /// <summary>Gets a token that is cancelled when it ends.</summary>
    public CancellationToken Ended { get; } = ends.Token;

    public Ending? Ending => Volatile.Read(ref _ending);

    /// <summary>Gets or sets the sites whose data reaches the child, as it said last; <see langword="null"/> on the child.</summary>
    public IReadOnlySet<Guid>? Sites { get; set; }

    /// <summary>Sends, and waits while much is on its way already. Never from the loop that reads (spec FED §5): two sites would wait for each other.</summary>
    public async Task SendAsync(Envelope message, CancellationToken ct)
    {
        await _room.WaitAsync(ct).ConfigureAwait(false);
        _outgoing.Writer.TryWrite((message, true));
    }

    /// <summary>Sends without waiting: answers to what was read.</summary>
    public void Post(Envelope message)
    {
        if (Interlocked.Increment(ref _posted) > MaxPosted)
        {
            End(FedErrors.ProtocolInvalidCode);
            return;
        }

        _outgoing.Writer.TryWrite((message, false));
    }

    /// <summary>Writes what was sent, in its order, until the session ends.</summary>
    public async Task WriteAsync(Func<Envelope, CancellationToken, Task> write, CancellationToken cut)
    {
        await foreach (var (message, waited) in _outgoing.Reader.ReadAllAsync(Ended).ConfigureAwait(false))
        {
            await write(message, cut).ConfigureAwait(false);
            if (waited)
            {
                _room.Release();
            }
            else
            {
                Interlocked.Decrement(ref _posted);
            }
        }
    }

    /// <summary>Ends it; the first reason counts.</summary>
    /// <param name="reason">An error code.</param>
    /// <param name="said">Whether the other site gave the reason.</param>
    public void End(string reason, bool said = false)
    {
        if (Interlocked.CompareExchange(ref _ending, new Ending(reason, true, said), null) is null)
        {
            ends.Cancel();
        }
    }
}

/// <summary>Why there is no session.</summary>
/// <param name="Reason">An error code.</param>
/// <param name="Connected">Whether there was one.</param>
/// <param name="Said">Whether the other site itself gave the reason.</param>
internal sealed record Ending(string Reason, bool Connected, bool Said);

/// <summary>What a site does on one session: a central stores, a child sends and answers.</summary>
internal interface ILinkWork
{
    /// <summary>Works as long as the session stands. When it returns or fails before, the session ends.</summary>
    Task RunAsync(CancellationToken ct);

    /// <summary>Works a message off; the next one is read when it returns, so it must come to an end by itself. It sends with <see cref="LinkSession.Post"/> only.</summary>
    Task ReceiveAsync(Envelope message, CancellationToken ct);
}

/// <summary>Gives each session its work.</summary>
internal interface ILinkWorks
{
    /// <returns>The work, or <see langword="null"/> when there is none for the role of the link.</returns>
    ILinkWork? For(LinkSession session);
}

/// <summary>
/// The sessions of this node (spec FED §5), the same for the site that dials and the one that listens. One message at a time is read, so what a site sends
/// too fast waits in its own network buffers; nothing of this site waits for a link.
/// </summary>
internal sealed class LinkSessions(LinkStore links, LinkStates states, LocalSite site, TimeProvider time, ILogger<LinkSessions> logger, ILinkWorks? works = null, ReceivedStore? received = null)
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

    /// <summary>
    /// This site and every site whose data reaches it (spec FED §4). What the children connected to this node said counts at once, also while the database is away.
    /// </summary>
    public Task<IReadOnlySet<Guid>> SitesBelowAsync(CancellationToken ct) =>
        states.SitesBelowAsync(_running.Values.Where(s => s.Sites is not null).ToDictionary(s => s.Entry.Link.Id, s => s.Sites!), ct);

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
    /// <returns>Why it ended, or why there was none.</returns>
    public async Task<Ending> RunAsync(LinkEntry entry, IAsyncStreamReader<Envelope> reader, Func<Envelope, CancellationToken, Task> write, bool dials, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(write);
        var (peer, refusal) = await GreetAsync(entry, reader, write, dials, ct).ConfigureAwait(false);
        if (peer is null)
        {
            return refusal!;
        }

        if (await states.BeginAsync(entry.Link.Id, ct).ConfigureAwait(false) is not { } number)
        {
            // Deleted on another node, and not yet known here.
            return new Ending(FedErrors.LinkRevokedCode, false, false);
        }

        using var ends = new CancellationTokenSource();
        var session = new LinkSession(entry, number, peer, ends);
        if (entry.Link.Role == FederationRole.Central)
        {
            Handshake.SitesRefusal(peer.Sites, site, out var sites);
            session.Sites = sites;
        }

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
            var clock = ClockOf(peer.Now);
            var (protocol, version) = ((int)Math.Min(peer.Protocol, Handshake.Protocol), Cut(peer.ProductVersion));
            var sites = session.Sites;
            await states.ConnectedAsync(entry.Link.Id, session.Number, version, protocol, clock, sites ?? new HashSet<Guid>(), ct).ConfigureAwait(false);
            FederationLog.Connected(logger, entry.Link.Id.Value, entry.Link.Peer!.Name, session.Number, version, protocol);
            if (clock.Duration() >= ClockTolerance)
            {
                FederationLog.ClockDiffers(logger, entry.Link.Peer.Name, entry.Link.Id.Value, (int)clock.TotalSeconds);
            }

            await ExchangeAsync(session, reader, write, clock, sites).ConfigureAwait(false);
        }
        finally
        {
            links.Changed -= OnChanged;
            session.End(FedErrors.LinkLostCode);
            _running.TryRemove(new KeyValuePair<FederationLinkId, LinkSession>(entry.Link.Id, session));
        }

        var ending = session.Ending!;
        FederationLog.Disconnected(logger, entry.Link.Id.Value, ending.Reason);
        await StoreAsync(entry, () => states.EndedAsync(entry.Link.Id, session.Number, ending, CancellationToken.None)).ConfigureAwait(false);
        return ending;
    }

    private async Task<(Hello? Peer, Ending? Refusal)> GreetAsync(
        LinkEntry entry, IAsyncStreamReader<Envelope> reader, Func<Envelope, CancellationToken, Task> write, bool dials, CancellationToken ct)
    {
        using var limit = new CancellationTokenSource(SilenceLimit, time);
        using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, limit.Token);
        try
        {
            async Task GreetAsync() =>
                await write(new Envelope { Hello = Handshake.Hello(entry, site, await SitesBelowAsync(both.Token).ConfigureAwait(false), await PositionsAsync().ConfigureAwait(false), time.GetUtcNow()) }, both.Token).ConfigureAwait(false);
            async Task<IReadOnlyList<Position>> PositionsAsync() =>
                entry.Link.Role == FederationRole.Central && received is not null ? await received.PositionsAsync(entry.Link.Id, both.Token).ConfigureAwait(false) : [];
            if (dials)
            {
                await GreetAsync().ConfigureAwait(false);
            }

            if (!await reader.MoveNext(both.Token).ConfigureAwait(false))
            {
                return (null, new Ending(FedErrors.LinkLostCode, false, false));
            }

            if (reader.Current is { BodyCase: Envelope.BodyOneofCase.Refused } refused)
            {
                return (null, new Ending(CodeOf(refused.Refused), false, true));
            }

            var hello = reader.Current.Hello;
            if ((hello is null ? FedErrors.ProtocolInvalidCode : Handshake.Refusal(links.Find(entry.Link.Id)?.Link) ?? Handshake.Refusal(hello, entry, site)) is { } code)
            {
                await write(new Envelope { Refused = new Refused { Code = code } }, both.Token).ConfigureAwait(false);
                return (null, new Ending(code, false, false));
            }

            if (!dials)
            {
                await GreetAsync().ConfigureAwait(false);
            }

            return (hello, null);
        }
        catch (Exception ex) when (IsLoss(ex) && !ct.IsCancellationRequested)
        {
            return (null, new Ending(limit.IsCancellationRequested ? FedErrors.LinkSilentCode : dials ? FedErrors.LinkUnreachableCode : FedErrors.LinkLostCode, false, false));
        }
    }

    private async Task ExchangeAsync(LinkSession session, IAsyncStreamReader<Envelope> reader, Func<Envelope, CancellationToken, Task> write, TimeSpan clock, IReadOnlySet<Guid>? stored)
    {
        // To cancel a read or a write ends the whole call, so that is the last thing done: first this site says why it ends.
        using var cut = new CancellationTokenSource();
        var heard = new Heard(time.GetUtcNow(), clock, Waiting: true);
        var work = works?.For(session);
        var read = ReadAsync(session, work, reader, v => Volatile.Write(ref heard, v), cut.Token);
        var written = session.WriteAsync(write, cut.Token);
        Task[] own = [written, BeatAsync(session, () => Volatile.Read(ref heard)), StoreAsync(session, () => Volatile.Read(ref heard), stored), .. work is null ? Array.Empty<Task>() : [work.RunAsync(session.Ended)]];
        await Task.WhenAny([read, .. own]).ConfigureAwait(false);
        session.End(FedErrors.LinkLostCode);
        using (var limit = new CancellationTokenSource(_farewell, time))
        {
            try
            {
                await written.WaitAsync(limit.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (!read.IsCompleted && written.IsCompleted)
                {
                    await write(new Envelope { Refused = new Refused { Code = session.Ending!.Reason } }, limit.Token).ConfigureAwait(false);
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

    private async Task ReadAsync(LinkSession session, ILinkWork? work, IAsyncStreamReader<Envelope> reader, Action<Heard> heard, CancellationToken cut)
    {
        var clock = ClockOf(session.Peer.Now);
        while (await NextAsync().ConfigureAwait(false))
        {
            var message = reader.Current;
            if (session.Ended.IsCancellationRequested && message.BodyCase != Envelope.BodyOneofCase.Refused)
            {
                continue;
            }

            clock = message.Heartbeat is { } beat ? ClockOf(beat.Now) : clock;
            heard(new Heard(time.GetUtcNow(), clock, Waiting: false));
            switch (message.BodyCase)
            {
                case Envelope.BodyOneofCase.Refused:
                    session.End(CodeOf(message.Refused), said: true);
                    return;

                case Envelope.BodyOneofCase.Sites when session.Entry.Link.Role == FederationRole.Central:
                    if (Handshake.SitesRefusal(message.Sites.Sites_, site, out var sites) is { } code)
                    {
                        session.End(code);
                        return;
                    }

                    // Stored with the next sign of life; the ring is looked for with these from now on.
                    session.Sites = sites;
                    break;

                case Envelope.BodyOneofCase.Request when session.Entry.Link.Role == FederationRole.Child:
                    session.Post(new Envelope { Response = new Response { Id = message.Request.Id, Error = FedErrors.RequestUnsupportedCode } });
                    break;

                default:
                    // What is left without work is a message of a later release, or one that is not for this role.
                    await (work?.ReceiveAsync(message, session.Ended) ?? Task.CompletedTask).ConfigureAwait(false);
                    break;
            }
        }

        // Only the time in which this site waits for a word is silence of the other one: a slow database here is none.
        Task<bool> NextAsync()
        {
            heard(new Heard(time.GetUtcNow(), clock, Waiting: true));
            return reader.MoveNext(cut);
        }
    }

    private async Task BeatAsync(LinkSession session, Func<Heard> heard)
    {
        using var timer = new PeriodicTimer(HeartbeatInterval, time);
        while (await timer.WaitForNextTickAsync(session.Ended).ConfigureAwait(false))
        {
            if (heard() is { Waiting: true } last && time.GetUtcNow() - last.At >= SilenceLimit)
            {
                session.End(FedErrors.LinkSilentCode);
                return;
            }

            session.Post(new Envelope { Heartbeat = new Heartbeat { Now = time.GetUtcNow().ToUnixTimeMilliseconds() } });
        }
    }

    /// <summary>Keeps the state of the link in the database, apart from the beat: a slow database must not make this site look dead.</summary>
    /// <param name="session">The session.</param>
    /// <param name="heard">When the other site was last heard.</param>
    /// <param name="stored">The sites that are in the database already: what the child said since can be newer.</param>
    private async Task StoreAsync(LinkSession session, Func<Heard> heard, IReadOnlySet<Guid>? stored)
    {
        var link = session.Entry.Link;
        IReadOnlySet<Guid>? told = null;
        using var timer = new PeriodicTimer(HeartbeatInterval, time);
        do
        {
            var last = heard();
            var newest = true;
            await StoreAsync(session.Entry, async () => newest = await states.SeenAsync(link.Id, session.Number, last.Waiting ? last.At : time.GetUtcNow(), last.Clock, session.Ended).ConfigureAwait(false)).ConfigureAwait(false);
            if (!newest)
            {
                // Another node has the link now, or it was deleted.
                session.End(FedErrors.LinkReplacedCode);
                return;
            }

            if (link.Role != FederationRole.Child)
            {
                var sites = session.Sites!;
                if (!ReferenceEquals(sites, stored))
                {
                    await StoreAsync(session.Entry, async () =>
                    {
                        await states.SitesAsync(link.Id, session.Number, sites, session.Ended).ConfigureAwait(false);
                        stored = sites;
                    }).ConfigureAwait(false);
                }

                continue;
            }

            IReadOnlySet<Guid>? below = null;
            await StoreAsync(session.Entry, async () => below = await SitesBelowAsync(session.Ended).ConfigureAwait(false)).ConfigureAwait(false);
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

    /// <summary>A version of the other site goes into the log and onto a page.</summary>
    private static string Cut(string text) => string.Concat(text.Where(c => c is > ' ' and < '\x7f').Take(64));

    private static bool IsLoss(Exception ex) => ex is OperationCanceledException or RpcException or IOException or InvalidOperationException or HttpRequestException;

    /// <summary>When something last came or this site began to wait for it, how the clock of the other site stood, and whether this site waits for a word now.</summary>
    private sealed record Heard(DateTimeOffset At, TimeSpan Clock, bool Waiting);
}

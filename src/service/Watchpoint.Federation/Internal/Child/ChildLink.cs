using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Contracts;
using Watchpoint.Federation.Internal.Central;
using Watchpoint.Federation.Internal.Links;
using Watchpoint.Federation.Internal.Session;
using Watchpoint.Federation.Protocol;
using Watchpoint.Health.Contracts;
using Watchpoint.Pipeline.Contracts;
using Watchpoint.Registry.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.Federation.Internal.Child;

/// <summary>What the feeds of a child read.</summary>
internal sealed record ChildServices(
    SiteData Data, LinkStore Links, ILogConsumerFactory Consumers, IEventLogReader Reader, IRegistryReader Registry, IStateReader States, IStateChangeFeed Changes, IHealthReader? Health, TimeProvider Time,
    ErasureStore Erasures, LinkAudit Audit, IPersonalDataLimit? PersonalLimit = null);

/// <summary>What a child does on a session (spec FED §5): each way sends by itself, and one look a second says whether what may leave is still the same.</summary>
internal sealed class ChildLink : ILinkWork
{
    private static readonly TimeSpan _look = TimeSpan.FromSeconds(1);

    private readonly LinkSession _session;
    private readonly ChildServices _services;
    private readonly ILogger _logger;
    private readonly Feed[] _ways;
    private readonly ErasureFeed _erasures;

    public ChildLink(LinkSession session, ChildServices services, ILogger logger)
    {
        (_session, _services, _logger) = (session, services, logger);
        _ways = [new PictureFeed(session, services, Current, logger), new LogFeed(session, LogStream.Log, services, Current, logger), new LogFeed(session, LogStream.Sys, services, Current, logger)];
        _erasures = new ErasureFeed(session, services.Erasures, services.Audit, (kind, id, at, document) => Outgoing.Make(services.Data.Site, kind, id, at, document), _ways, Current, services.Time, logger);
    }

    public Task RunAsync(CancellationToken ct)
    {
        return Task.WhenAll(_erasures.RunAsync(ct), SendAsync());

        async Task SendAsync()
        {
            await _erasures.Known.WaitAsync(ct).ConfigureAwait(false);
            await Task.WhenAll([WatchAsync(ct), .. _ways.Select(w => w.RunAsync(ct))]).ConfigureAwait(false);
        }
    }

    public Task ReceiveAsync(Envelope message, CancellationToken ct)
    {
        if (message.Stored is { } position)
        {
            Array.ForEach(_ways, w => w.Stored(position));
            _erasures.Stored(position);
        }

        return Task.CompletedTask;
    }

    /// <summary>
    /// A right taken away counts at once: what is sent is made when it leaves, and the central is told what it must not have any more (spec FED §7). Another filter, which somebody chose, is a new
    /// begin. Another sight is none: while devices are added at a site it changes every second.
    /// </summary>
    private async Task WatchAsync(CancellationToken ct)
    {
        var begun = false;
        (string? Filter, Sight? Sight) last = default;
        using var timer = new PeriodicTimer(_look, _services.Time);
        do
        {
            try
            {
                var now = Current();
                var filter = now is null ? null : FilterRules.Write(now.Filter);
                if (begun && filter != last.Filter)
                {
                    Array.ForEach(_ways, w => w.Restart());
                }
                else if (begun && !Equals(now?.Sight, last.Sight))
                {
                    Array.ForEach(_ways, w => w.SightChanged());
                }

                (begun, last) = (true, (filter, now?.Sight));
            }
#pragma warning disable CA1031 // Who cannot say what may leave now is asked again; the ways ask for each batch themselves.
            catch (Exception ex)
#pragma warning restore CA1031
            {
                FederationLog.FeedFailed(_logger, ex, _session.Entry.Link.Id.Value, "sight");
            }
        }
        while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
    }

    /// <summary>What may leave now; <see langword="null"/> while nobody has chosen it, or there is no identity whose rights would say.</summary>
    private Outgoing? Current() => _services.Links.Find(_session.Entry.Link.Id)?.Link is { Status: FederationLinkStatus.Paired, Filter: { } filter, Identity: { } identity }
        ? new Outgoing(_services.Data, filter, new Sight(_services.Data.Rights, _services.Data.AlarmVisibility, identity, _services.Time.GetUtcNow()), _services.Erasures.Before(_session.Entry.Link.Id), _services.Time.GetUtcNow() - _services.PersonalLimit?.Limit)
        : null;
}

/// <summary>The work of this site for each of its links.</summary>
internal sealed class LinkWorks(Func<ChildServices> services, ReceivedStore store, TimeProvider time, ILogger<LinkWorks> logger) : ILinkWorks
{
    public ILinkWork For(LinkSession session) => session.Entry.Link.Role == FederationRole.Child ? new ChildLink(session, services(), logger) : new CentralLink(session, store, time, logger);
}

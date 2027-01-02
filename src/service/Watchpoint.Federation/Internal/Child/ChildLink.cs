using Microsoft.Extensions.Logging;
using Watchpoint.Federation.Contracts;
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
    SiteData Data, LinkStore Links, ILogConsumerFactory Consumers, IEventLogReader Reader, IRegistryReader Registry, IStateReader States, IStateChangeFeed Changes, IHealthReader? Health, TimeProvider Time);

/// <summary>What a child does on a session (spec FED §5): each way sends by itself, so that a flood in one never holds back the other.</summary>
internal sealed class ChildLink : ILinkWork
{
    private readonly LinkSession _session;
    private readonly ChildServices _services;
    private readonly LogFeed[] _logs;
    private readonly PictureFeed _picture;

    public ChildLink(LinkSession session, ChildServices services, ILogger logger)
    {
        (_session, _services) = (session, services);
        _logs = [new LogFeed(session, LogStream.Log, services, Current, logger), new LogFeed(session, LogStream.Sys, services, Current, logger)];
        _picture = new PictureFeed(session, services, Current, () => Array.ForEach(_logs, l => l.SendAlarmsAgain()), logger);
    }

    public Task RunAsync(CancellationToken ct) => Task.WhenAll([_picture.RunAsync(ct), .. _logs.Select(l => l.RunAsync(ct))]);

    public Task ReceiveAsync(Envelope message, CancellationToken ct)
    {
        if (message.Stored is { } position)
        {
            Array.ForEach(_logs, l => l.Stored(position));
            _picture.Stored(position);
        }

        return Task.CompletedTask;
    }

    /// <summary>What may leave now; <see langword="null"/> while nobody has chosen it, or there is no identity whose rights would say.</summary>
    private Outgoing? Current() => _services.Links.Find(_session.Entry.Link.Id)?.Link is { Status: FederationLinkStatus.Paired, Filter: { } filter, Identity: { } identity }
        ? new Outgoing(_services.Data, filter, new Sight(_services.Data.Rights, _services.Data.AlarmVisibility, identity, _services.Time.GetUtcNow()))
        : null;
}

/// <summary>The work of this site for each of its links.</summary>
internal sealed class LinkWorks(ChildServices services, ILogger<LinkWorks> logger) : ILinkWorks
{
    public ILinkWork? For(LinkSession session) => session.Entry.Link.Role == FederationRole.Child ? new ChildLink(session, services, logger) : null;
}

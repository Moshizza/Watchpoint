using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Values;
using Watchpoint.Model.Contracts;
using Watchpoint.Notifications.Contracts;
using Watchpoint.Notifications.Internal.Configuration;
using Watchpoint.Notifications.Internal.Outbox;
using Watchpoint.Notifications.Internal.Storage;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Notifications.Internal.Channels.Sms.Modem;

/// <summary>Who sends the messages of a channel.</summary>
internal enum Turn
{
    /// <summary>This node.</summary>
    Mine,

    /// <summary>Another node, which is alive.</summary>
    Other,

    /// <summary>The node with the modem is away: nobody can send.</summary>
    Nobody,
}

/// <summary>
/// Which node uses a modem (spec NOT §9.2). A modem has one user at a time in the whole site: a row in the database says who, for two minutes at a time.
/// A serial port belongs to its node; a gateway goes to any node, and to another one when that node stops.
/// </summary>
internal sealed class ModemDesk(
    IDbContextFactory<NotificationsDbContext> factory,
    NotificationConfigStore config,
    ChannelRegistry channels,
    QuotaGate counters,
    TimeProvider time,
    ILogger<ModemDesk> logger,
    ModemNode node,
    ISystemEventPublisher? events = null) : IPinMemory, IModemStatus
{
    public const string EventKind = "notifications.modemFault";

    /// <summary>How long a node keeps a modem without a sign of life.</summary>
    public static readonly TimeSpan Hold = TimeSpan.FromMinutes(2);

    public static readonly SystemEventDefinition Definition = SystemEventDefinition.Create(EventKind, Severity.Warning, [], ("channel", "string"), ("status", "string"));

    private readonly Guid _me = Guid.NewGuid();
    private readonly DateTimeOffset _started = time.GetUtcNow();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _held = new(StringComparer.Ordinal);

    /// <summary>Whether a channel is a modem.</summary>
    public static bool IsModem(ChannelDocument channel) => channel is { Kind: ChannelKind.Sms, Sms: { Provider: SmsProviders.Modem, Modem: not null } };

    /// <summary>A modem that another channel has already: each would open its port and try its PIN.</summary>
    /// <param name="document">The channel.</param>
    /// <param name="others">The other channels, also those that are switched off.</param>
    public static IReadOnlyList<DocumentProblem> AlreadyUsed(ChannelDocument document, IEnumerable<ChannelDocument> others) =>
        IsModem(document) && others.Any(o => IsModem(o) && Same(document.Sms!.Modem!, o.Sms!.Modem!)) ? [new DocumentProblem("/sms/modem", NotificationErrors.ChannelInvalid, "modem_in_use")] : [];

    private static bool Same(ModemSettings a, ModemSettings b)
    {
        static bool Equal(string? x, string? y) => string.Equals(x?.Trim(), y?.Trim(), StringComparison.OrdinalIgnoreCase);
        if (a.Host is { Length: > 0 } || b.Host is { Length: > 0 })
        {
            return Equal(a.Host, b.Host) && a.TcpPort == b.TcpPort;
        }

        // One by its name and one by its id may be the same node.
        return Equal(a.Port, b.Port) && (Equal(a.Node, b.Node) || Guid.TryParse(a.Node, out _) != Guid.TryParse(b.Node, out _));
    }

    /// <summary>Says who sends the messages of a channel now, and takes a modem that is free.</summary>
    public async Task<Turn> TurnAsync(string instance, CancellationToken ct)
    {
        if (!(await config.GetAsync(ct).ConfigureAwait(false)).Channels.TryGetValue(instance, out var stored) || !IsModem(stored.Document))
        {
            return Turn.Mine;
        }

        var now = time.GetUtcNow();
        var modem = stored.Document.Sms!.Modem!;
        var serial = modem.Host is not { Length: > 0 };
        var may = !serial || node.Is(modem.Node);
        if (may && _held.TryGetValue(instance, out var until) && until - now > Hold * 0.75)
        {
            return Turn.Mine;
        }

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await RowAsync(db, instance, now, ct).ConfigureAwait(false);
        var end = now + Hold;

        // Nobody else can use a serial port: a holder that is not this process was this node before it started again.
        if (may && await db.Modems.Where(m => m.Instance == instance && (serial || m.Holder == _me || m.HeldUntil < now))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Holder, _me).SetProperty(m => m.HeldUntil, end), ct).ConfigureAwait(false) == 1)
        {
            _held[instance] = end;
            return Turn.Mine;
        }

        _held.TryRemove(instance, out _);

        // Right after a start of the whole site the other node may just need a little longer.
        return now - _started < Hold || await db.Modems.AnyAsync(m => m.Instance == instance && m.HeldUntil >= now, ct).ConfigureAwait(false) ? Turn.Other : Turn.Nobody;
    }

    /// <summary>Looks after every modem once: keeps those of this node, checks them, and notes when the node of another one is away.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        foreach (var channel in (await config.GetAsync(ct).ConfigureAwait(false)).Channels.Values.Select(c => c.Document).Where(c => c.Enabled && IsModem(c)))
        {
            try
            {
                switch (await TurnAsync(channel.InstanceId, ct).ConfigureAwait(false))
                {
                    case Turn.Mine:
                        using (var lease = await channels.LeaseAsync(channel.InstanceId, ct).ConfigureAwait(false))
                        {
                            if (lease?.Channel is GsmModemChannel modem && await modem.CheckAsync(ct).ConfigureAwait(false) is { } state)
                            {
                                await NoteAsync(channel.InstanceId, state, ct).ConfigureAwait(false);
                            }
                        }

                        break;
                    case Turn.Nobody:
                        await NoteAsync(channel.InstanceId, new ModemState(ModemStatus.NodeAway), ct).ConfigureAwait(false);
                        break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                NotificationsLog.WorkerFailed(logger, ex, channel.InstanceId);
            }
        }
    }

    /// <summary>Gives the gateways back when this node stops: another node goes on at once. A serial port waits for its node.</summary>
    public async Task ReleaseAsync(CancellationToken ct)
    {
        var gateways = (await config.GetAsync(ct).ConfigureAwait(false)).Channels.Values.Where(c => IsModem(c.Document) && c.Document.Sms!.Modem!.Host is { Length: > 0 })
            .Select(c => c.Document.InstanceId).ToList();
        var past = time.GetUtcNow().AddSeconds(-1);
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Modems.Where(m => m.Holder == _me && gateways.Contains(m.Instance)).ExecuteUpdateAsync(s => s.SetProperty(m => m.HeldUntil, past), ct).ConfigureAwait(false);
        _held.Clear();
    }

    /// <summary>Notes the state for the health of the site. A fault that is still there at the second look is an event, once an hour for a modem.</summary>
    private async Task NoteAsync(string instance, ModemState state, CancellationToken ct)
    {
        await using (var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false))
        {
            var before = await db.Modems.AsNoTracking().Where(m => m.Instance == instance).Select(m => m.Status).FirstOrDefaultAsync(ct).ConfigureAwait(false);
            await db.Modems.Where(m => m.Instance == instance).ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, state.Status).SetProperty(m => m.Signal, state.Signal), ct).ConfigureAwait(false);
            if (state.Status == ModemStatus.Ready || before is null or ModemStatus.Ready)
            {
                return;
            }
        }

        if (!await counters.OnceAnHourAsync("modem", instance, time.GetUtcNow(), ct).ConfigureAwait(false))
        {
            return;
        }

        NotificationsLog.ModemFault(logger, instance, state.Status, state.Signal);
        if (events is not null)
        {
            await events.PublishAsync(EventKind, new Dictionary<string, WpValue> { ["channel"] = WpValue.String(instance), ["status"] = WpValue.String(state.Status) }, null, RecordOrigin.System, ct)
                .ConfigureAwait(false);
        }
    }

    public async Task<IReadOnlyList<ModemReading>> ModemsAsync(CancellationToken ct)
    {
        var modems = (await config.GetAsync(ct).ConfigureAwait(false)).Channels.Values.Where(c => c.Document.Enabled && IsModem(c.Document)).Select(c => c.Document.InstanceId).ToList();
        if (modems.Count == 0)
        {
            return [];
        }

        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await db.Modems.AsNoTracking().Where(m => modems.Contains(m.Instance)).ToListAsync(ct).ConfigureAwait(false);
        return [.. rows.Where(m => m.Status is not null).OrderBy(m => m.Instance, StringComparer.Ordinal).Select(m => new ModemReading(m.Instance, m.Status!, m.Signal))];
    }

    public async Task<bool> MayTryAsync(string instance, Guid pin, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await RowAsync(db, instance, time.GetUtcNow(), ct).ConfigureAwait(false);

        // Noted before it is tried: a node that dies in between must not try it again and again.
        return await db.Modems.Where(m => m.Instance == instance && (m.TriedPin == null || m.TriedPin != pin))
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.TriedPin, pin), ct).ConfigureAwait(false) == 1;
    }

    public async Task AcceptedAsync(string instance, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await db.Modems.Where(m => m.Instance == instance && m.TriedPin != null).ExecuteUpdateAsync(s => s.SetProperty(m => m.TriedPin, (Guid?)null), ct).ConfigureAwait(false);
    }

    /// <summary>Makes the row of a modem. The node that should have it gets the usual time to take it.</summary>
    private static async Task RowAsync(NotificationsDbContext db, string instance, DateTimeOffset now, CancellationToken ct)
    {
        if (await db.Modems.AnyAsync(m => m.Instance == instance, ct).ConfigureAwait(false))
        {
            return;
        }

        var free = now.AddSeconds(-1);
        if (db.IsPostgres)
        {
            await db.Database.ExecuteSqlAsync($"INSERT INTO wp_notifications.modems (instance, held_until) VALUES ({instance}, {free}) ON CONFLICT DO NOTHING", ct).ConfigureAwait(false);
        }
        else
        {
            db.Modems.Add(new ModemRecord { Instance = instance, HeldUntil = free });
            await db.SaveChangesAsync(ct).ConfigureAwait(false);
        }
    }
}

/// <summary>The name and the id of this node.</summary>
internal sealed record ModemNode(string? Name, Guid? Id)
{
    /// <summary>Whether a setting means this node.</summary>
    public bool Is(string? node) => !string.IsNullOrWhiteSpace(node) && (string.Equals(node.Trim(), Name, StringComparison.OrdinalIgnoreCase) || (Id is { } id && Guid.TryParse(node, out var other) && other == id));
}

/// <summary>Looks after the modems every 30 s.</summary>
internal sealed class ModemWatch(ModemDesk desk, NotificationsReady ready, TimeProvider time, ILogger<ModemWatch> logger) : BackgroundService
{
    private static readonly TimeSpan _every = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await ready.WaitAsync(stoppingToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(_every, time);
            do
            {
                try
                {
                    await desk.RunOnceAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    NotificationsLog.WorkerFailed(logger, ex, "modem");
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // stopping
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await desk.ReleaseAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            NotificationsLog.WorkerFailed(logger, ex, "modem");
        }
    }
}

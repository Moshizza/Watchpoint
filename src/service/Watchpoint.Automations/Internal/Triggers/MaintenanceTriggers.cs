using System.Threading.Channels;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Values;
using Watchpoint.Registry.Contracts;

namespace Watchpoint.Automations.Internal.Triggers;

/// <summary>
/// Starts automations when maintenance starts or ends (spec AUT §6), on the node that runs the automations: it decides by its own view of the maintenance whether
/// they are paused, so it must have seen the change. The id of the run comes from the automation, the period and what happened to it.
/// </summary>
/// <param name="maintenance">The periods.</param>
/// <param name="catalog">The automations in force.</param>
/// <param name="runs">The runs.</param>
/// <param name="journal">Their log.</param>
/// <param name="registry">The places.</param>
/// <param name="time">The clock.</param>
internal sealed class MaintenanceTriggers(IAutomationMaintenance maintenance, AutomationCatalog catalog, RunStore runs, RunJournal journal, IRegistryReader registry, TimeProvider time)
{
    /// <summary>How old a change may be that a node still looks at when it begins: as old as the oldest start that may run, and shorter than runs are remembered.</summary>
    public static readonly TimeSpan LooksBack = AutomationReader.LongestStartAge;

    /// <summary>Looks at what happened a short while ago, then at every change, until cancelled.</summary>
    /// <param name="ct">Cancelled when this node does not run the automations any more.</param>
    /// <returns>A task.</returns>
    public async Task RunAsync(CancellationToken ct)
    {
        // One that waits is enough: a look finds everything.
        var looks = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        void Wake() => looks.Writer.TryWrite(true);

        maintenance.Changed += Wake;
        try
        {
            Wake();
            await foreach (var _ in looks.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                await LookAsync(ct).ConfigureAwait(false);
            }
        }
        finally
        {
            maintenance.Changed -= Wake;
        }
    }

    private async Task LookAsync(CancellationToken ct)
    {
        if (!catalog.All.Values.Any(a => a.Compiled?.Automation is { Enabled: true, Trigger: Trigger.Maintenance }))
        {
            return;
        }

        var changes = await maintenance.RecentAsync(time.GetUtcNow() - LooksBack, ct).ConfigureAwait(false);
        await journal.CatchUpAsync(ct).ConfigureAwait(false);
        foreach (var change in changes.OrderBy(c => c.At))
        {
            foreach (var live in catalog.All.Values.OrderBy(a => a.Id.Value))
            {
                if (live.Compiled?.Automation is not { Enabled: true, Trigger: Trigger.Maintenance trigger } automation || change.At < live.PublishedAt
                    || !trigger.Changes.Contains(change.Change) || !Concerns(change, automation.Location))
                {
                    continue;
                }

                var run = AutomationRecords.RunOf(live.Id, $"maintenance|{change.Period:N}|{change.Change}", change.At);
                if (!runs.Knows(run))
                {
                    await journal.AskAsync(run, new StartRequestedBody(live.Id, live.Version, change.At, new Dictionary<string, WpValue>(StringComparer.Ordinal)
                    {
                        ["time"] = WpValue.Timestamp(change.At.ToUniversalTime()),
                        ["change"] = WpValue.String(change.Change == MaintenanceEdge.Started ? "started" : "ended"),
                        ["period"] = WpValue.String(change.Period.ToString("D")),
                        ["wholeSite"] = WpValue.Bool(change.Locations.Count == 0),
                    }), ct).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Whether a period covers the place of an automation or a part of it; one without a place looks at every period.</summary>
    private bool Concerns(MaintenanceHappened change, LocationId? place) => place is not { } at || change.Locations.Count == 0
        || registry.GetAncestors(at).Select(l => l.Id).Append(at).Intersect(change.Locations).Any()
        || change.Locations.Any(l => registry.GetAncestors(l).Any(a => a.Id == at));
}

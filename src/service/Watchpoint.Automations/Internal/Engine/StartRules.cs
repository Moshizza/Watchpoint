using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;

namespace Watchpoint.Automations.Internal.Engine;

/// <summary>What becomes of a start.</summary>
internal abstract record StartVerdict
{
    private StartVerdict()
    {
    }

    /// <summary>It runs.</summary>
    /// <param name="Replaces">The runs that end for it.</param>
    internal sealed record Runs(IReadOnlyList<RunState> Replaces) : StartVerdict;

    /// <summary>It waits for another run to end.</summary>
    /// <param name="Drops">The start that has to go for it.</param>
    internal sealed record Waits(RunStart? Drops) : StartVerdict;

    /// <summary>It does not run.</summary>
    /// <param name="Reason">Why: a code.</param>
    internal sealed record Skipped(string Reason) : StartVerdict;
}

/// <summary>Which start runs (spec AUT §7.2): loops, limits and what happens while the automation runs already. No clock, no log.</summary>
internal static class StartRules
{
    /// <summary>The most automations that may have led to a run.</summary>
    public const int MaxChain = 5;

    /// <summary>The most starts of an automation that wait.</summary>
    public const int MaxQueued = 50;

    /// <summary>Decides about a start.</summary>
    /// <param name="automation">The automation, in the version that starts.</param>
    /// <param name="start">The start.</param>
    /// <param name="store">The runs.</param>
    /// <param name="site">The limits of the site.</param>
    /// <param name="now">The time.</param>
    /// <returns>The verdict.</returns>
    public static StartVerdict Decide(Automation automation, RunStart start, RunStore store, AutomationsOptions site, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(automation);
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(site);
        if (now - start.RequestedAt > automation.Limits.MaxStartAge)
        {
            return new StartVerdict.Skipped(AutomationErrors.StartTooOld);
        }

        if (start.Chain.Contains(start.Automation) || start.Chain.Count >= MaxChain)
        {
            return new StartVerdict.Skipped(AutomationErrors.StartLoop);
        }

        var minute = store.StartsSince(now - TimeSpan.FromMinutes(1));
        if (minute.Count(a => a == start.Automation) >= automation.Limits.MaxStartsPerMinute)
        {
            return new StartVerdict.Skipped(AutomationErrors.StartRateLimit);
        }

        // What protects life is not held back because others are busy; its own limits hold.
        var open = store.Open();
        if (!automation.Safety && (minute.Count >= site.MaxStartsPerMinute || open.Count >= site.MaxRunning))
        {
            return new StartVerdict.Skipped(AutomationErrors.StartSiteLimit);
        }

        var same = open.Where(r => r.Automation == start.Automation && r.Key == start.Key).ToList();
        var waiting = store.Queued().Where(q => q.Automation == start.Automation && q.Key == start.Key).ToList();
        return automation.Concurrency.Policy switch
        {
            ConcurrencyPolicy.Parallel when same.Count >= automation.Concurrency.MaxParallel => new StartVerdict.Skipped(AutomationErrors.StartParallelLimit),
            ConcurrencyPolicy.SkipIfRunning when same.Count > 0 => new StartVerdict.Skipped(AutomationErrors.StartRunning),
            ConcurrencyPolicy.Queue when same.Count > 0 || waiting.Count > 0 => new StartVerdict.Waits(waiting.Count >= MaxQueued ? waiting[0] : null),
            ConcurrencyPolicy.Replace => new StartVerdict.Runs(same),
            _ => new StartVerdict.Runs([]),
        };
    }
}

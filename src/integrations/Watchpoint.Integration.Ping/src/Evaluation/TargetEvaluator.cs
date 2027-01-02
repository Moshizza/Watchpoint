using Watchpoint.Integration.Ping.Checks;
using Watchpoint.Kernel.Values;

namespace Watchpoint.Integration.Ping.Evaluation;

/// <summary>The state of a target (the <c>status</c> enum of the check capabilities).</summary>
internal enum TargetStatus
{
    /// <summary>Not known yet, or masked by a down parent.</summary>
    Unknown,

    /// <summary>Reachable within thresholds.</summary>
    Up,

    /// <summary>Reachable but slow, lossy or with unexpected content.</summary>
    Degraded,

    /// <summary>Unreachable for <c>downAfter</c> consecutive rounds.</summary>
    Down,
}

/// <summary>The classification of one round (spec C-PING §6.4).</summary>
internal enum RoundOutcome
{
    /// <summary>Success within thresholds.</summary>
    Good,

    /// <summary>Success above a threshold, or HTTP content not matched.</summary>
    Degraded,

    /// <summary>Failure.</summary>
    Bad,
}

/// <summary>The reported (effective) state of a target: its own state, or unknown when masked by a down parent.</summary>
internal readonly record struct EffectiveState(TargetStatus Status, bool ParentDown)
{
    public static EffectiveState Initial { get; } = new(TargetStatus.Unknown, false);

    /// <summary>Gets the wire code of the status.</summary>
    public string Code => TargetEvaluator.Code(Status);
}

/// <summary>Window, thresholds and hysteresis of one target. Pure: no I/O, no clock of its own (PING-U-013…016).</summary>
internal sealed class TargetEvaluator(PingTarget target)
{
    public const string ParentDownReason = "parentDown";

    private int _bad;
    private int _good;
    private DateTimeOffset? _lastCertificateWarning;

    /// <summary>Gets the target's own state, without the parent dependency.</summary>
    public TargetStatus Own { get; private set; } = TargetStatus.Unknown;

    /// <summary>Gets a value indicating whether its last round failed.</summary>
    public bool Failing => _bad > 0;

    /// <summary>Gets or sets the last reported effective state.</summary>
    public EffectiveState Reported { get; set; } = EffectiveState.Initial;

    /// <summary>Gets the target.</summary>
    public PingTarget Target { get; } = target;

    /// <summary>Classifies a round result against the target's thresholds.</summary>
    public static RoundOutcome Classify(PingTarget target, CheckResult result)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(result);
        if (!result.Success)
        {
            return RoundOutcome.Bad;
        }

        var slow = result.TimeMs is { } time && time > target.DegradedRtt.TotalMilliseconds;
        var lossy = result.LossPercent is { } loss && loss > target.DegradedLoss;
        return slow || lossy || result.ContentMatched == false ? RoundOutcome.Degraded : RoundOutcome.Good;
    }

    /// <summary>Applies a round and returns the new own state.</summary>
    public TargetStatus Apply(RoundOutcome outcome)
    {
        switch (outcome)
        {
            case RoundOutcome.Bad:
                _good = 0;
                _bad++;
                if (_bad >= Target.DownAfter)
                {
                    Own = TargetStatus.Down;
                }

                break;
            case RoundOutcome.Good:
                _bad = 0;
                _good++;
                if (Own != TargetStatus.Up && _good >= Target.UpAfter)
                {
                    Own = TargetStatus.Up;
                }

                break;
            default:
                _bad = 0;
                if (Own is TargetStatus.Up or TargetStatus.Degraded)
                {
                    // Degraded immediately when up; recovery to up needs upAfter good rounds again.
                    _good = 0;
                    Own = TargetStatus.Degraded;
                }
                else
                {
                    // While down or unknown a degraded round counts as good for recovery.
                    _good++;
                    if (_good >= Target.UpAfter)
                    {
                        _good = 0;
                        Own = TargetStatus.Degraded;
                    }
                }

                break;
        }

        return Own;
    }

    /// <summary>Gets the effective state given whether an ancestor is down.</summary>
    public EffectiveState Effective(bool parentDown) =>
        parentDown ? new EffectiveState(TargetStatus.Unknown, true) : new EffectiveState(Own, false);

    /// <summary>Whether a certificate-expiring event is due now: at most once per day while within the warning days.</summary>
    public bool CertificateWarningDue(int days, DateTimeOffset now)
    {
        var warningDays = Target.Http?.CertificateWarningDays ?? 0;
        if (warningDays <= 0 || days > warningDays)
        {
            _lastCertificateWarning = null;
            return false;
        }

        if (_lastCertificateWarning is { } last && now - last < TimeSpan.FromDays(1))
        {
            return false;
        }

        _lastCertificateWarning = now;
        return true;
    }

    /// <summary>The events of a transition between effective states (none to or from a parent-masked state).</summary>
    public static IReadOnlyList<string> TransitionEvents(EffectiveState from, EffectiveState to)
    {
        if (from == to || from.ParentDown || to.ParentDown)
        {
            return [];
        }

        var events = new List<string>(2);
        if (to.Status == TargetStatus.Down)
        {
            events.Add("wentDown");
        }

        if (from.Status == TargetStatus.Down && to.Status is TargetStatus.Up or TargetStatus.Degraded)
        {
            events.Add("cameUp");
        }

        if (to.Status == TargetStatus.Degraded)
        {
            events.Add("degraded");
        }

        return events;
    }

    /// <summary>The device health connectivity of a status.</summary>
    public static Connectivity Health(TargetStatus status) => status switch
    {
        TargetStatus.Up => Connectivity.Online,
        TargetStatus.Degraded => Connectivity.Degraded,
        TargetStatus.Down => Connectivity.Offline,
        _ => Connectivity.Unknown,
    };

    /// <summary>The wire code of a status.</summary>
    public static string Code(TargetStatus status) => status switch
    {
        TargetStatus.Up => "up",
        TargetStatus.Degraded => "degraded",
        TargetStatus.Down => "down",
        _ => "unknown",
    };
}

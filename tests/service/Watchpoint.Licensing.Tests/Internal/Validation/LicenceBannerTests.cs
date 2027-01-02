using Shouldly;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Contracts;
using Watchpoint.Licensing.Format;
using Watchpoint.Licensing.Internal.Validation;
using Xunit;

namespace Watchpoint.Licensing.Tests.Internal.Validation;

/// <summary>What the screens say about the licence, and to whom (spec LIC §10, §11).</summary>
public sealed class LicenceBannerTests
{
    private static readonly DateTimeOffset _now = new(2027, 3, 1, 8, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(LicenceState.Licensed, LicenceModelKind.Subscription, 30, LicenceIssueKind.TermEnding, "termEnding", false)]
    [InlineData(LicenceState.Licensed, LicenceModelKind.Subscription, 7.01, LicenceIssueKind.TermEnding, "termEnding", false)]
    [InlineData(LicenceState.Licensed, LicenceModelKind.Subscription, 7, LicenceIssueKind.TermEnding, "termEnding", true)]
    [InlineData(LicenceState.Licensed, LicenceModelKind.Demo, 5, LicenceIssueKind.TrialEnding, "trialEnding", true)]
    [InlineData(LicenceState.Trial, LicenceModelKind.Trial, 5, LicenceIssueKind.TrialEnding, "trialEnding", true)]
    [InlineData(LicenceState.Trial, LicenceModelKind.Trial, 20, null, "trial", true)]
    [InlineData(LicenceState.Licensed, LicenceModelKind.Subscription, 100, null, null, true)]
    [InlineData(LicenceState.Grace, LicenceModelKind.Subscription, 5, LicenceIssueKind.TermEnding, "grace", true)]
    [InlineData(LicenceState.Restricted, LicenceModelKind.Subscription, 5, LicenceIssueKind.TermEnding, "restricted", true)]
    public async Task LIC_U_241_The_screens_tell_the_end_with_its_date_first_who_manages_the_licence_and_what_is_worse_before_it(
        LicenceState state, LicenceModelKind model, double days, LicenceIssueKind? issue, string? code, bool everybody)
    {
        var until = _now.AddDays(days);
        LicenceIssue[] issues = issue is { } kind ? [new LicenceIssue(kind, _now, null, new Dictionary<string, object?>())] : [];
        var gate = new Gate(new LicenceStatus(state, issues, new LicenceSummary("L-1", 1, "professional", model, until, []), Usage.Empty(_now), _now));
        var screens = new Screens();

        await new LicenceBanner(gate, screens).StartAsync(TestContext.Current.CancellationToken);

        screens.Shown.ShouldBe((code, code is "termEnding" or "trialEnding" ? until : null, everybody ? null : "config.licence"));
    }

    private sealed class Gate(LicenceStatus status) : ILicenceGate
    {
        public event Action<LicenceStatus>? Changed
        {
            add { }
            remove { }
        }

        public LicenceStatus Status => status;

        public bool ReportSchedulesPaused => false;

        public bool IsAllowed(string feature) => true;

        public bool MayGoOn(string feature) => IsAllowed(feature);

        public QuotaCheck CheckQuota(QuotaName quota, decimal projected) => throw new NotSupportedException();
    }

    private sealed class Screens : ILiveSystemPublisher
    {
        public (string? Code, DateTimeOffset? Until, string? Only) Shown { get; private set; }

        public void SetLicenceBanner(string? banner, DateTimeOffset? until = null, PermissionCode? only = null) => Shown = (banner, until, only?.Value);

        public void PublishNotice(NoticeMessage notice) => throw new NotSupportedException();

        public void SetMaintenance(bool active) => throw new NotSupportedException();

        public void SetClusterAlert(string? alert) => throw new NotSupportedException();
    }
}

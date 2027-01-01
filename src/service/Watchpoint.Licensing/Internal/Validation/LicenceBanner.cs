using Microsoft.Extensions.Hosting;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Kernel.Ids;
using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>Shows the licence state on the <c>system</c> topic (spec LIC §11); a licensed or not yet known site shows none.</summary>
internal sealed class LicenceBanner(ILicenceGate gate, ILiveSystemPublisher publisher) : IHostedService
{
    private static readonly PermissionCode _manage = PermissionCode.FromTrusted("config.licence");

    public Task StartAsync(CancellationToken cancellationToken)
    {
        gate.Changed += Show;
        Show(gate.Status);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        gate.Changed -= Show;
        return Task.CompletedTask;
    }

    private void Show(LicenceStatus status)
    {
        var code = status.State switch
        {
            LicenceState.Trial or LicenceState.Licensed when status.Issues.Any(i => i.Kind == LicenceIssueKind.TrialEnding) => "trialEnding",
            LicenceState.Licensed when status.Issues.Any(i => i.Kind == LicenceIssueKind.TermEnding) => "termEnding",
            LicenceState.Trial => "trial",
            LicenceState.Grace => "grace",
            LicenceState.Restricted => "restricted",
            LicenceState.Unlicensed => "unlicensed",
            _ => null,
        };
        var ends = code is "trialEnding" or "termEnding";
        publisher.SetLicenceBanner(code, ends ? status.Licence?.ValidUntil : null, ends && !TermNotice.ForEverybody(status) ? _manage : null);
    }
}

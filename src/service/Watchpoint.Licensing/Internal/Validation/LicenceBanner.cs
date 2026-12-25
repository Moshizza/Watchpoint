using Microsoft.Extensions.Hosting;
using Watchpoint.Api.Contracts.Live;
using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>Shows the licence state on the <c>system</c> topic (spec LIC §11); a licensed or not yet known site shows none.</summary>
internal sealed class LicenceBanner(ILicenceGate gate, ILiveSystemPublisher publisher) : IHostedService
{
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

    private void Show(LicenceStatus status) => publisher.SetLicenceBanner(status.State switch
    {
        LicenceState.Trial when status.Issues.Any(i => i.Kind == LicenceIssueKind.TrialEnding) => "trialEnding",
        LicenceState.Trial => "trial",
        LicenceState.Grace => "grace",
        LicenceState.Restricted => "restricted",
        LicenceState.Unlicensed => "unlicensed",
        _ => null,
    });
}

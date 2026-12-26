using Watchpoint.Cluster.Contracts;
using Watchpoint.Licensing.Contracts;

namespace Watchpoint.Licensing.Internal.Validation;

/// <summary>What the last evaluation, or the one of the run before, says about this node (spec LIC §10).</summary>
internal sealed class NodeStanding(LicenceValidator validator) : INodeStanding
{
    public DateTimeOffset? StandbyUntil =>
        (validator.Cached ?? validator.LastKnown)?.Issues.FirstOrDefault(i => i.Kind == LicenceIssueKind.NodeNotLicensed) is { } issue ? issue.GraceUntil ?? issue.Since : null;
}

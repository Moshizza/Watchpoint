using Watchpoint.Api.Contracts;
using Watchpoint.Cluster.Contracts;
using Watchpoint.Cluster.Internal.Membership;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Cluster.Internal;

/// <summary>The API is read-only while the node is isolated (spec CLU §4, CLU-U-011): writes answer <c>cluster.no_quorum</c>.</summary>
internal sealed class ClusterWriteGate(MembershipService membership) : IApiWriteGate
{
    private static readonly Error _noQuorum = ClusterErrors.NoQuorum();

    public Error? Refusal => membership.HasQuorum ? null : _noQuorum;
}

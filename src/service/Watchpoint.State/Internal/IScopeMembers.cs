using Watchpoint.Model.Contracts;
using Watchpoint.State.Contracts;

namespace Watchpoint.State.Internal;

/// <summary>The counters with who they count, as <see cref="Live.VisibleAggregates"/> needs them (spec STA §6.4).</summary>
internal interface IScopeMembers : IAggregateReader
{
    /// <summary>
    /// A number that moves with every change of who belongs to which aggregate scope, readable from any thread;
    /// <c>-1</c> while such a change is under way.
    /// </summary>
    long MembershipStamp { get; }

    /// <summary>Gets the aggregate scopes of an entity, from any thread.</summary>
    bool TryGetScopes(Guid id, out IReadOnlyList<AggregateScope> scopes);

    /// <summary>Gets the overall state of an entity, from any thread.</summary>
    bool TryGetState(Guid id, out OverallState state);
}

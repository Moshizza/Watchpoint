using Watchpoint.Configuration.Contracts;

namespace Watchpoint.Alarms.Contracts;

/// <summary>What scripts declare once a draft is published (SCR §7): a rule may name a kind that comes with the same publish, and none that goes with it.</summary>
public interface IDraftEventKinds
{
    /// <summary>Whether a script declares a kind of event once a draft is published.</summary>
    /// <param name="kind">The kind, <c>script.&lt;key&gt;.&lt;name&gt;</c>.</param>
    /// <param name="draft">The entries of the draft.</param>
    /// <returns><see langword="true"/> when it exists.</returns>
    bool Exists(string kind, IReadOnlyCollection<DraftEntry> draft);
}

/// <summary>Who uses the kinds of events that scripts declare.</summary>
public interface IEventKindUses
{
    /// <summary>Gets the rules in force that name one of the kinds and that a draft leaves as they are.</summary>
    /// <param name="kinds">The kinds, as in the catalogue of system events.</param>
    /// <param name="draft">The entries of the draft.</param>
    /// <returns>The rules, by key.</returns>
    IReadOnlyList<ObjectUse> UsersOf(IReadOnlySet<string> kinds, IReadOnlyCollection<DraftEntry> draft);
}

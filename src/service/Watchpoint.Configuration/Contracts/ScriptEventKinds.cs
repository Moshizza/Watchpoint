using System.Text.Json;

namespace Watchpoint.Configuration.Contracts;

/// <summary>What scripts declare once a draft is published (SCR §7): an alarm rule or an automation may name a kind that comes with the same publish, and none that goes with it.</summary>
public interface IDraftEventKinds
{
    /// <summary>The fields of a kind of event, when a script declares it once a draft is published.</summary>
    /// <param name="kind">The kind, <c>script.&lt;key&gt;.&lt;name&gt;</c>.</param>
    /// <param name="draft">The entries of the draft.</param>
    /// <returns>The JSON schema of its payload; <see langword="null"/>: no script declares it.</returns>
    JsonElement? Find(string kind, IReadOnlyCollection<DraftEntry> draft);
}

/// <summary>Who uses the kinds of events that scripts declare. Each module that can name them has one.</summary>
public interface IEventKindUses
{
    /// <summary>Gets the objects in force that name one of the kinds and that a draft leaves as they are.</summary>
    /// <param name="kinds">The kinds, as in the catalogue of system events.</param>
    /// <param name="draft">The entries of the draft.</param>
    /// <returns>The objects, by name.</returns>
    IReadOnlyList<ObjectUse> UsersOf(IReadOnlySet<string> kinds, IReadOnlyCollection<DraftEntry> draft);
}

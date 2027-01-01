using Watchpoint.Kernel.Values;
using Watchpoint.Pipeline.Contracts;

namespace Watchpoint.Events.Contracts;

/// <summary>
/// The kinds of events that the scripts of the site declare (spec EVT §6, SCR §7). They come and go with the published scripts. Every node has them,
/// in <see cref="ISystemEventCatalogue"/> beside those of the product, which never take a name of theirs.
/// </summary>
public interface IScriptEventCatalogue
{
    /// <summary>How every such kind begins: <c>script.&lt;key of the script&gt;.&lt;name&gt;</c>.</summary>
    const string Prefix = "script.";

    /// <summary>The title key of all of them: their titles are texts of the site.</summary>
    const string TitleKey = "events.script.title";

    /// <summary>Other kinds than before.</summary>
    event EventHandler? Changed;

    /// <summary>Takes the kinds of all published scripts; others of scripts are gone.</summary>
    /// <param name="definitions">The definitions.</param>
    /// <exception cref="ArgumentException">A kind does not begin with <see cref="Prefix"/>.</exception>
    void Replace(IReadOnlyList<SystemEventDefinition> definitions);
}

/// <summary>Writes the events of scripts to the log (spec EVT §6).</summary>
public interface IScriptEvents
{
    /// <summary>Writes an event to the system stream. Written again with the same id within the duplicate window of the log, it is there once.</summary>
    /// <param name="eventId">The record id.</param>
    /// <param name="definition">What the version of the script that emits it declares.</param>
    /// <param name="payload">The payload; the caller checked it against the definition.</param>
    /// <param name="cause">The script, its run, and how far this is from what began it.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task that completes when the log acknowledged the record.</returns>
    ValueTask EmitAsync(Guid eventId, SystemEventDefinition definition, IReadOnlyDictionary<string, WpValue> payload, ScriptCause cause, CancellationToken ct);
}

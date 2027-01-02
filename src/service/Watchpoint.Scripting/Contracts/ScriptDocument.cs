using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;

namespace Watchpoint.Scripting.Contracts;

/// <summary>A published, compiled version of a script (the <c>scripts.script</c> object, SCR §6), as it is deployed.</summary>
/// <param name="ScriptId">The script.</param>
/// <param name="Key">Its key (logs, events).</param>
/// <param name="Version">The published version.</param>
/// <param name="Entry">The entry module (a <see cref="ScriptModuleSource.Specifier"/>).</param>
/// <param name="Modules">The compiled modules of the script and the site libraries it imports.</param>
public sealed record ScriptDocument(Guid ScriptId, string Key, long Version, string Entry, IReadOnlyList<ScriptModuleSource> Modules)
{
    /// <summary>Gets the script user it acts as. Without one every call of the script is refused.</summary>
    public UserId Identity { get; init; }

    /// <summary>Gets the HTTP entries it may use (SCR §9).</summary>
    public IReadOnlyList<Guid> HttpEndpoints { get; init; } = [];

    /// <summary>Gets the events it declares, and no others may it emit (SCR §7 <c>events</c>).</summary>
    public IReadOnlyList<SystemEventDefinition> EventTypes { get; init; } = [];

    /// <summary>Gets the limits.</summary>
    public ScriptLimits Limits { get; init; } = ScriptLimits.Default;

    /// <summary>Gets whether the script runs (a disabled script is not deployed).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// Gets the age beyond which events buffered while the script host was down are skipped instead of delivered
    /// (<c>skipStaleAfter</c>, SCR §5), or <see langword="null"/> to deliver them all.
    /// </summary>
    public TimeSpan? SkipStaleAfter { get; init; }
}

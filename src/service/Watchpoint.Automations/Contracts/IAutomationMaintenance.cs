using Watchpoint.Kernel.Ids;

namespace Watchpoint.Automations.Contracts;

/// <summary>Whether maintenance pauses the automations that do not protect life (spec AUT §7.5); the host connects it to the maintenance periods.</summary>
public interface IAutomationMaintenance
{
    /// <summary>Whether a period that pauses automations covers a place now.</summary>
    /// <param name="place">The place of the automation; <see langword="null"/>: the whole site, which only a period for the whole site covers.</param>
    /// <returns>Whether one does.</returns>
    bool Pauses(LocationId? place);
}

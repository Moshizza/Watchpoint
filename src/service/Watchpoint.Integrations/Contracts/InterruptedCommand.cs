namespace Watchpoint.Integrations.Contracts;

/// <summary>
/// The result of a command that was given to a connector that then stopped (spec IRT §9): nobody knows whether it reached the system. The runtime answers it with the
/// category <c>ConnectionDown</c> and this message.
/// </summary>
public static class InterruptedCommand
{
    /// <summary>The key of the message.</summary>
    public const string Key = "commandInterrupted";
}

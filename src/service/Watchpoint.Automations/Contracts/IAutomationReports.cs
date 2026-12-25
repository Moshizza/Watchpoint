using Watchpoint.Kernel.Ids;

namespace Watchpoint.Automations.Contracts;

/// <summary>Tells the operators what happened to the automations as a whole; the host connects it to the system events.</summary>
public interface IAutomationReports
{
    /// <summary>Runs were ended because the log of the runs lost records (spec AUT §7.1). Nothing starts again by itself.</summary>
    /// <param name="runs">How many.</param>
    /// <param name="automations">The names of their automations.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    ValueTask RunsInterruptedAsync(int runs, IReadOnlyList<string> automations, CancellationToken ct);

    /// <summary>A run was ended instead of resumed, because maintenance or somebody held it too long (spec AUT §7.5): what it began is not finished.</summary>
    /// <param name="automation">The name of its automation.</param>
    /// <param name="run">The run.</param>
    /// <param name="steps">How many steps it had begun.</param>
    /// <param name="place">The step it stood at.</param>
    /// <param name="stood">How long it stood.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>A task.</returns>
    ValueTask RunNotResumedAsync(string automation, AutomationRunId run, int steps, string place, TimeSpan stood, CancellationToken ct);
}

/// <summary>Published automations that do not do what they should (spec AUT §11).</summary>
/// <param name="CannotRun">Those that are on and cannot run: their document no longer fits, or their identity cannot be used.</param>
/// <param name="NotFirst">Those that protect life and whose commands no longer go before all others.</param>
public sealed record AutomationFaults(int CannotRun, int NotFirst);

/// <summary>Finds published automations that do not do what they should.</summary>
public interface IAutomationFaults
{
    /// <summary>Checks now.</summary>
    /// <returns>The numbers.</returns>
    AutomationFaults Find();
}

using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Commands.Contracts;

/// <summary>
/// Uses up step-up proofs (spec CMD §5 step 8): one proof, one action. Whatever leads to a critical command by the hand of a person takes its proof here, so that
/// the same proof serves neither two commands nor a command and the start of an automation.
/// </summary>
public interface IStepUpProofs
{
    /// <summary>Checks a proof and uses it up.</summary>
    /// <param name="token">The proof.</param>
    /// <param name="session">The session it must belong to.</param>
    /// <param name="now">The time.</param>
    /// <returns>Success, or <c>identity.stepup.required</c> or <c>identity.stepup.invalid</c>.</returns>
    Result Consume(string? token, SessionId session, DateTimeOffset now);
}

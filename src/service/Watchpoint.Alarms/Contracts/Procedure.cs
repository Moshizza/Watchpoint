using System.Text.Json;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Alarms.Contracts;

/// <summary>
/// An operator procedure attached to alarms (spec ALM §12): steps the operator goes through, in order; a question's answer can jump forward
/// to another step (branching). Every save makes a new version; an alarm keeps the version it was raised with.
/// </summary>
/// <param name="Id">The procedure.</param>
/// <param name="Name">The name.</param>
/// <param name="Steps">The steps, 1–100.</param>
/// <param name="Version">The version (1, then + 1 on every save).</param>
public sealed record Procedure(ProcedureId Id, LocalizedName Name, IReadOnlyList<ProcedureStep> Steps, long Version);

/// <summary>A step of a procedure (spec ALM §12).</summary>
/// <param name="Id">The step id, <c>^[a-z0-9-]{1,32}$</c>, unique in the procedure.</param>
/// <param name="Kind">The kind.</param>
/// <param name="Label">The label.</param>
/// <param name="Mandatory">Whether closing the alarm needs an answer (when the step is reachable).</param>
/// <param name="Parameters">
/// The parameters per kind: Checklist <c>{ items: [label] }</c>; Question <c>{ choices: [{ value, label }] }</c>; Input
/// <c>{ type: "text" | "number" | "choice" | "photo", choices? }</c>; Call <c>{ contactSource: "location" | "fixed", phone?, intercomDevice? }</c>;
/// Action <c>{ command: { path, arguments?, device? } }</c> or <c>{ automation: id }</c>; Wait <c>{ duration }</c> (ISO 8601).
/// </param>
/// <param name="Branches">Jumps forward by answer (question and choice input steps).</param>
public sealed record ProcedureStep(string Id, ProcedureStepKind Kind, LocalizedName Label, bool Mandatory, JsonElement? Parameters = null,
    IReadOnlyList<Branch>? Branches = null);

/// <summary>The kinds of procedure steps and the answer each expects (spec ALM §12).</summary>
public enum ProcedureStepKind
{
    /// <summary>Text to follow; answered <c>done</c>.</summary>
    Instruction,

    /// <summary>Items to tick; answered with the indexes of all items, comma-separated.</summary>
    Checklist,

    /// <summary>A question with choices; answered with a choice value.</summary>
    Question,

    /// <summary>A value to enter (text, number, choice, or the id of a photo).</summary>
    Input,

    /// <summary>A call to make (phone from the source's location, or fixed); answered <c>called</c>.</summary>
    Call,

    /// <summary>A device command (sent by the operator through CMD with their rights) or an automation; answered with the accepted command id.</summary>
    Action,

    /// <summary>A pause of the given duration; answered <c>waited</c>.</summary>
    Wait,
}

/// <summary>A branch: the answer that jumps to a later step.</summary>
/// <param name="Answer">The answer value.</param>
/// <param name="GotoStepId">The step to continue with (after this one).</param>
public sealed record Branch(string Answer, string GotoStepId);

/// <summary>Storage of procedures: every version is kept, so that alarms show the version they were raised with (spec ALM §12).</summary>
public interface IProcedureStore
{
    /// <summary>Lists every stored version, deleted procedures included.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The versions and whether their procedure was deleted.</returns>
    Task<IReadOnlyList<(Procedure Procedure, bool Deleted)>> ListAsync(CancellationToken ct);

    /// <summary>Stores a new version.</summary>
    /// <param name="procedure">The version.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>A task.</returns>
    Task SaveAsync(Procedure procedure, CancellationToken ct);

    /// <summary>Marks a procedure deleted (its versions stay for the alarms that use them).</summary>
    /// <param name="id">The procedure.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>Whether it existed.</returns>
    Task<bool> DeleteAsync(ProcedureId id, CancellationToken ct);
}

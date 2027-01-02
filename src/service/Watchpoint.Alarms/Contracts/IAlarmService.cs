using Watchpoint.Api.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Model.Documents;

namespace Watchpoint.Alarms.Contracts;

/// <summary>The outcome of one id of a batch.</summary>
/// <param name="Id">The alarm.</param>
/// <param name="Error">Why it failed; <see langword="null"/> when it succeeded.</param>
public sealed record BatchItemResult(AlarmId Id, Error? Error);

/// <summary>The outcome of a batch: one result per id.</summary>
/// <param name="Items">The results, in the order of the request.</param>
public sealed record BatchResult(IReadOnlyList<BatchItemResult> Items);

/// <summary>Operator actions on alarms (spec ALM §7.3). Each runs on the alarm's partition.</summary>
public interface IAlarmService
{
    /// <summary>Acknowledges an alarm.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome; <c>alarms.already_acknowledged</c> (arguments <c>by</c>, <c>at</c>) when someone was first.</returns>
    Task<Result> AcknowledgeAsync(AlarmId id, AlarmActor actor, CancellationToken ct);

    /// <summary>Acknowledges up to 500 alarms.</summary>
    /// <param name="ids">The alarms.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>One result per id.</returns>
    Task<Result<BatchResult>> AcknowledgeManyAsync(IReadOnlyList<AlarmId> ids, AlarmActor actor, CancellationToken ct);

    /// <summary>Adds a comment.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="text">The text, 1 to 2,000 characters.</param>
    /// <param name="attachments">Attached files.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    Task<Result> CommentAsync(AlarmId id, AlarmActor actor, string text, IReadOnlyList<FileId>? attachments, CancellationToken ct);

    /// <summary>Transfers an alarm to a user or a group.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="newOwner">The new owner.</param>
    /// <param name="message">A message for the new owner.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    Task<Result> TransferAsync(AlarmId id, AlarmActor actor, AlarmOwner newOwner, string? message, CancellationToken ct);

    /// <summary>Takes ownership of an alarm.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    Task<Result> TakeOwnershipAsync(AlarmId id, AlarmActor actor, CancellationToken ct);

    /// <summary>Shelves an alarm.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="duration">For how long.</param>
    /// <param name="reason">Why.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    Task<Result> ShelveAsync(AlarmId id, AlarmActor actor, TimeSpan duration, string reason, CancellationToken ct);

    /// <summary>Ends the shelving of an alarm.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    Task<Result> UnshelveAsync(AlarmId id, AlarmActor actor, CancellationToken ct);

    /// <summary>Closes an alarm.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="report">The report, required by some rules.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    Task<Result> CloseAsync(AlarmId id, AlarmActor actor, string? report, CancellationToken ct);

    /// <summary>Closes an alarm whatever state it is in, acknowledging it when nobody has: for an automation that knows that nothing is left to do.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor; the right to acknowledge is needed too when nobody has.</param>
    /// <param name="report">The report, when the rule requires one.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome; one that is closed already is fine.</returns>
    Task<Result> FinishAsync(AlarmId id, AlarmActor actor, string? report, CancellationToken ct);

    /// <summary>Gives an alarm another priority.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor: a more urgent one needs the right to acknowledge, a less urgent one that to close, for the old and the new priority.</param>
    /// <param name="priority">The priority, 1 to 1000.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    Task<Result> SetPriorityAsync(AlarmId id, AlarmActor actor, int priority, CancellationToken ct);

    /// <summary>Answers a step of the alarm's procedure.</summary>
    /// <param name="id">The alarm.</param>
    /// <param name="actor">The actor.</param>
    /// <param name="stepId">The step.</param>
    /// <param name="answer">The answer.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The outcome.</returns>
    Task<Result> AnswerProcedureStepAsync(AlarmId id, AlarmActor actor, string stepId, ProcedureAnswer answer, CancellationToken ct);
}

/// <summary>Which alarms a query or a live subscription wants (spec ALM §8).</summary>
/// <param name="MinPriority">The lowest priority number.</param>
/// <param name="MaxPriority">The highest priority number.</param>
/// <param name="States">The states.</param>
/// <param name="LocationsSubtree">Locations, with their descendants.</param>
/// <param name="Categories">Device categories.</param>
/// <param name="Mine">Only alarms owned by <paramref name="ForUser"/>.</param>
/// <param name="Unassigned">Only alarms without an owner.</param>
/// <param name="ForUser">The user <paramref name="Mine"/> is about.</param>
/// <param name="Rules">The rules.</param>
/// <param name="Workstation">The session's workstation, for the audience check (ALM §13).</param>
public sealed record AlarmFilter(
    int? MinPriority = null,
    int? MaxPriority = null,
    IReadOnlyList<AlarmState>? States = null,
    IReadOnlyList<LocationId>? LocationsSubtree = null,
    IReadOnlyList<Category>? Categories = null,
    bool? Mine = null,
    bool? Unassigned = null,
    UserId? ForUser = null,
    IReadOnlyList<AlarmRuleId>? Rules = null,
    WorkstationId? Workstation = null)
{
    /// <summary>Gets the filter that matches every open alarm.</summary>
    public static AlarmFilter All { get; } = new();
}

/// <summary>Counts of the alarms matching a filter (spec ALM §8).</summary>
/// <param name="Active">Open alarms that are not closed (shelved included).</param>
/// <param name="Unacknowledged">Alarms in state Active or ActiveResolved.</param>
/// <param name="Mine">Alarms owned by the user of the filter.</param>
/// <param name="ByBand">Open alarms by priority band name.</param>
public sealed record AlarmCounters(int Active, int Unacknowledged, int Mine, IReadOnlyDictionary<string, int> ByBand);

/// <summary>Queries over the alarms in memory (spec ALM §8).</summary>
public interface IAlarmQuery
{
    /// <summary>Gets the open alarms matching a filter, in every partition, most urgent first.</summary>
    /// <param name="filter">The filter.</param>
    /// <param name="scope">What the caller may see.</param>
    /// <returns>The alarms.</returns>
    IReadOnlyList<Alarm> GetActive(AlarmFilter filter, IVisibleScope scope);

    /// <summary>Gets an alarm: open, or closed less than 24 hours ago.</summary>
    /// <param name="id">The alarm.</param>
    /// <returns>The alarm, or <c>alarms.not_found</c>.</returns>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Naming", "CA1716:Identifiers should not match keywords", Justification = "Name fixed by spec ALM §8.")]
    Result<Alarm> Get(AlarmId id);

    /// <summary>Whether a user sees an alarm: place, priority and audience, as in the list.</summary>
    /// <param name="alarm">The alarm.</param>
    /// <param name="user">The user; the one <paramref name="scope"/> belongs to.</param>
    /// <param name="scope">What the user may see.</param>
    /// <returns><see langword="true"/> when they see it.</returns>
    bool Sees(Alarm alarm, UserId user, IVisibleScope scope);

    /// <summary>Counts the alarms matching a filter.</summary>
    /// <param name="filter">The filter.</param>
    /// <param name="scope">What the caller may see.</param>
    /// <returns>The counters.</returns>
    AlarmCounters GetCounters(AlarmFilter filter, IVisibleScope scope);
}

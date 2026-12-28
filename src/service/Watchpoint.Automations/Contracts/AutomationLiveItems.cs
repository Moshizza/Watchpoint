using MessagePack;

namespace Watchpoint.Automations.Contracts;

/// <summary>An item of the live topic <c>automationRuns</c> (spec AUT §10): how a run stands now. What else there is to know comes from <c>GET /automation-runs</c>.</summary>
/// <param name="Id">The run.</param>
/// <param name="AutomationId">The automation.</param>
/// <param name="Status"><c>requested</c>, <c>queued</c>, <c>running</c>, <c>held</c>, or <c>ended</c>: it is over, or did not run.</param>
/// <param name="At">The steps it is at.</param>
[MessagePackObject]
public sealed record AutomationRunLiveItem(
    [property: Key(0)] Guid Id,
    [property: Key(1)] Guid AutomationId,
    [property: Key(2)] string Status,
    [property: Key(3)] IReadOnlyList<string> At);

/// <summary>An item of the live topic <c>automationTasks</c> (spec AUT §10): a question for the subscriber. What it asks comes from <c>GET /automation-tasks</c>.</summary>
/// <param name="Run">The run that asks.</param>
/// <param name="Number">The number of the step that asks.</param>
/// <param name="Open">Whether it waits for an answer; <see langword="false"/> once, when it does not any more.</param>
[MessagePackObject]
public sealed record AutomationTaskLiveItem(
    [property: Key(0)] Guid Run,
    [property: Key(1)] int Number,
    [property: Key(2)] bool Open);

/// <summary>
/// An item of the live topic <c>automationScreens</c> (spec AUT §10): an automation shows cameras to the subscriber. What it shows comes from
/// <c>GET /automation-screens/{run}/{number}</c>.
/// </summary>
/// <param name="Run">The run.</param>
/// <param name="Number">The number of the step.</param>
/// <param name="AutomationId">The automation: a new item of the same one takes the place of the last.</param>
[MessagePackObject]
public sealed record AutomationScreenLiveItem(
    [property: Key(0)] Guid Run,
    [property: Key(1)] int Number,
    [property: Key(2)] Guid AutomationId);

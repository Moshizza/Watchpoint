namespace Watchpoint.Automations.Internal.History;

/// <summary>How a run stands in the history (spec AUT §7.6).</summary>
internal enum RunStage
{
    /// <summary>Somebody starts it by hand; nobody decided about it yet.</summary>
    Requested,

    /// <summary>It waits for another run.</summary>
    Queued,

    /// <summary>It runs.</summary>
    Running,

    /// <summary>It is held, by somebody or by maintenance.</summary>
    Held,

    /// <summary>It came to its end.</summary>
    Succeeded,

    /// <summary>A step failed, or the flow said so.</summary>
    Failed,

    /// <summary>Somebody or a newer run ended it.</summary>
    Cancelled,

    /// <summary>It took longer than allowed.</summary>
    TimedOut,

    /// <summary>It did not run.</summary>
    Skipped,
}

/// <summary>Row of <c>wp_automations.runs</c>: a run, or a start that did not run, without the values it was started with.</summary>
internal sealed class RunRow
{
    public Guid Id { get; set; }

    public Guid AutomationId { get; set; }

    /// <summary>What the automation was called then: it may be gone.</summary>
    public string Name { get; set; } = string.Empty;

    public long? Version { get; set; }

    public RunStage Status { get; set; }

    /// <summary>The kind of the trigger; <see langword="null"/> for several starts in one row.</summary>
    public string? Kind { get; set; }

    public Guid? DeviceId { get; set; }

    public Guid? AlarmId { get; set; }

    /// <summary>The command whose result started it.</summary>
    public Guid? CommandId { get; set; }

    public Guid? StartedBy { get; set; }

    public DateTimeOffset RequestedAt { get; set; }

    public DateTimeOffset? StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public string? Error { get; set; }

    public string? Message { get; set; }

    /// <summary>There was a message, and it could hold personal data.</summary>
    public bool MessageLeftOut { get; set; }

    /// <summary>The step it ended at.</summary>
    public string? Step { get; set; }

    /// <summary>How many starts the row stands for.</summary>
    public int Count { get; set; } = 1;

    public Guid? CancelledBy { get; set; }

    /// <summary>Since when it is held; it stays when the run ends that way.</summary>
    public DateTimeOffset? HeldAt { get; set; }

    /// <summary>Who holds it, or did last.</summary>
    public Guid? HeldBy { get; set; }

    /// <summary>Whether maintenance holds it.</summary>
    public bool InMaintenance { get; set; }

    /// <summary>The run of another automation that started it.</summary>
    public Guid? CallerRun { get; set; }
}

/// <summary>Row of <c>wp_automations.run_steps</c>: a step of a run, without the values of variables.</summary>
internal sealed class RunStepRow
{
    public Guid RunId { get; set; }

    public int Number { get; set; }

    public string Step { get; set; } = string.Empty;

    public string? Branch { get; set; }

    public string? Error { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>The command or group it sent.</summary>
    public Guid? CommandId { get; set; }

    public bool CommandGroup { get; set; }

    public int? Succeeded { get; set; }

    public int? Failed { get; set; }

    /// <summary>The pictures it took (<see cref="Engine.RunPictures"/>).</summary>
    public string? Pictures { get; set; }
}

/// <summary>The row of <c>wp_automations.history</c>: up to where <c>WP_AUT</c> is in the tables.</summary>
internal sealed class HistoryPosition
{
    public int Id { get; set; }

    public int Generation { get; set; }

    public long Position { get; set; }
}

using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Api.Contracts;
using Watchpoint.Events.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Kernel.Text;

namespace Watchpoint.Scripting.Tests.Gateway;

/// <summary>The alarms as the gateway sees them. What the real module decides is tested there (ALM-U-290…).</summary>
internal sealed class FakeAlarms : IAutomationAlarms, IAlarmService, IAlarmQuery
{
    public List<AutomationAlarm> Asked { get; } = [];

    public List<(string What, AlarmId Alarm, AlarmActor Actor, string? Text)> Changes { get; } = [];

    public Dictionary<AlarmId, Alarm> Alarms { get; } = [];

    /// <summary>Refuses in the place of the module, by the number of the call.</summary>
    public Func<int, Error?> Refuses { get; set; } = _ => null;

    public (AlarmFilter Filter, IVisibleScope Scope)? Query { get; private set; }

    public Task<Result<AlarmId>> RaiseAsync(AutomationAlarm alarm, CancellationToken ct)
    {
        Asked.Add(alarm);
        if (Refuses(Asked.Count) is { } error)
        {
            return Task.FromResult<Result<AlarmId>>(error);
        }

        if (alarm.CountedIn is { } last && Alarms[last].IsOpen)
        {
            return Task.FromResult<Result<AlarmId>>(last);
        }

        Alarms[alarm.Id] = New(alarm.Id, alarm.Text, alarm.Priority, alarm.Device) with { RuleKey = alarm.ScriptRule! };
        return Task.FromResult<Result<AlarmId>>(alarm.Id);
    }

    public Task<Result> AcknowledgeAsync(AlarmId id, AlarmActor actor, CancellationToken ct) => Change("acknowledge", id, actor, null);

    public Task<Result> CommentAsync(AlarmId id, AlarmActor actor, string text, IReadOnlyList<FileId>? attachments, CancellationToken ct) => Change("comment", id, actor, text);

    public Task<Result> FinishAsync(AlarmId id, AlarmActor actor, string? report, CancellationToken ct) => Change("finish", id, actor, report);

    public IReadOnlyList<Alarm> GetActive(AlarmFilter filter, IVisibleScope scope)
    {
        Query = (filter, scope);
        return [.. Alarms.Values.Where(a => a.IsOpen).OrderBy(a => a.Priority)];
    }

    public Result<Alarm> Get(AlarmId id) => Alarms.TryGetValue(id, out var alarm) ? alarm : Error.NotFound(AlarmErrors.NotFound);

    /// <summary>Gets or sets who sees an alarm: whoever sees its device, unless a test says more.</summary>
    public Func<Alarm, UserId, bool> Shows { get; set; } = (_, _) => true;

    public bool Sees(Alarm alarm, UserId user, IVisibleScope scope) =>
        Shows(alarm, user) && (scope.IsEverything || (alarm.Source.Device is { } device && scope.Devices!.Contains(device)));

    public static Alarm New(AlarmId id, string title, int priority, DeviceId? device) => new()
    {
        Id = id,
        RuleId = AlarmRuleId.New(),
        RuleVersion = 1,
        RuleKey = "forced",
        Source = new AlarmSource(device),
        Partition = 0,
        State = AlarmState.Active,
        Priority = priority,
        InitialPriority = priority,
        Title = Message.Of("alarms.title", ("name", title)),
        RaisedAt = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero),
        LastOccurrenceAt = new DateTimeOffset(2026, 12, 24, 12, 0, 0, TimeSpan.Zero),
        Audience = new AlarmAudience([], []),
        Policy = new LifecyclePolicy(),
    };

    public Task<Result<BatchResult>> AcknowledgeManyAsync(IReadOnlyList<AlarmId> ids, AlarmActor actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> TransferAsync(AlarmId id, AlarmActor actor, AlarmOwner newOwner, string? message, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> TakeOwnershipAsync(AlarmId id, AlarmActor actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> ShelveAsync(AlarmId id, AlarmActor actor, TimeSpan duration, string reason, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> UnshelveAsync(AlarmId id, AlarmActor actor, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> CloseAsync(AlarmId id, AlarmActor actor, string? report, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> SetPriorityAsync(AlarmId id, AlarmActor actor, int priority, CancellationToken ct) => throw new NotSupportedException();

    public Task<Result> AnswerProcedureStepAsync(AlarmId id, AlarmActor actor, string stepId, ProcedureAnswer answer, CancellationToken ct) => throw new NotSupportedException();

    public AlarmCounters GetCounters(AlarmFilter filter, IVisibleScope scope) => throw new NotSupportedException();

    private Task<Result> Change(string what, AlarmId id, AlarmActor actor, string? text)
    {
        Changes.Add((what, id, actor, text));
        return Task.FromResult(Refuses(Changes.Count) is { } error ? error : Result.Success());
    }
}

/// <summary>The name in a title, with the language it was asked in.</summary>
internal sealed class FakeTitles : ITitleTexts
{
    public IReadOnlyList<string> Render(IReadOnlyList<Message> titles, string language) => [.. titles.Select(t => language + ": " + t.Args["name"])];
}

/// <summary>Keeps what is logged.</summary>
internal sealed class FakeLogger<T> : ILogger<T>
{
    public ConcurrentQueue<string> Entries { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Entries.Enqueue(formatter(state, exception));
}

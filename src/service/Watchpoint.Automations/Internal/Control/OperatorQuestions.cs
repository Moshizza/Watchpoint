using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Identity.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;
using Watchpoint.Rights.Contracts;

namespace Watchpoint.Automations.Internal.Control;

/// <summary>A question that waits for an answer.</summary>
/// <param name="Run">The run that asks.</param>
/// <param name="Step">The step that asks.</param>
/// <param name="Question">What it asks.</param>
internal sealed record OpenQuestion(RunState Run, StepUnderWay Step, Question Question);

/// <summary>
/// The questions of automations and their answers (spec AUT §7.4). Every node knows the open ones from the log; any node takes an answer and writes it there, and the
/// first one in the log counts.
/// </summary>
/// <param name="runs">The runs.</param>
/// <param name="journal">Their log.</param>
/// <param name="control">What is done for a person: its time limit and its audit.</param>
/// <param name="rights">The rights.</param>
/// <param name="groups">The members of the groups.</param>
/// <param name="names">The names of the users.</param>
/// <param name="time">The clock.</param>
internal sealed class OperatorQuestions(RunStore runs, RunJournal journal, AutomationControl control, IRightsEvaluator rights, IUserGroupService groups, IUserNames names, TimeProvider time)
{
    /// <summary>The open questions somebody may answer, the one whose time is over first at the top.</summary>
    /// <param name="caller">Who.</param>
    /// <returns>The questions.</returns>
    public IReadOnlyList<OpenQuestion> For(Caller caller) => For(caller, runs.Open());

    /// <summary>The open questions of one run that somebody may answer. The other runs are not looked at.</summary>
    /// <param name="caller">Who.</param>
    /// <param name="run">The run.</param>
    /// <returns>The questions; none: the run is over or not known.</returns>
    public IReadOnlyList<OpenQuestion> For(Caller caller, AutomationRunId run) => runs.Find(run) is { } open ? For(caller, [open]) : [];

    /// <summary>Answers a question.</summary>
    /// <param name="run">The run.</param>
    /// <param name="number">The number of the step that asks.</param>
    /// <param name="answer">The answer.</param>
    /// <param name="caller">Who answers.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>Success when this answer counts; <c>aut.task.over</c> for a question that is not open, or not for them.</returns>
    public async Task<Result> AnswerAsync(AutomationRunId run, int number, string? answer, Caller caller, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var done = await control.WithinAsync<bool>(async token =>
        {
            await journal.CatchUpAsync(token).ConfigureAwait(false);

            // One that is not for them is as one that does not exist.
            if (runs.IsCancelled(run) || For(caller, run).FirstOrDefault(q => q.Step.Number == number) is not { } open)
            {
                return Error.Conflict(AutomationErrors.TaskOver);
            }

            var text = answer?.Trim();
            if (Problem(open.Question, text) is { } problem)
            {
                return CommonErrors.ValidationFailed([problem]);
            }

            var record = await journal.AppendAsync(AutomationRecords.TaskAnswered,
                new TaskAnsweredBody(run, number, caller.User, names.NameOf(caller.User) ?? caller.User.Value.ToString("D"), text!), open.Run.Automation, run, token).ConfigureAwait(false);
            if (!runs.Counted(record))
            {
                // Somebody else was first, or its time was over.
                return Error.Conflict(AutomationErrors.TaskOver);
            }

            // What a person writes can be personal, and the audit is never erased; a choice is one of the flow's own words.
            await control.AuditAsync("automations.answered", open.Run.Automation, run, caller, ct, step: open.Step.Number, answer: open.Question.Kind == QuestionKind.Text ? null : text).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        return done.TryGetValue(out _, out var error) ? Result.Success() : error;
    }

    private IReadOnlyList<OpenQuestion> For(Caller caller, IReadOnlyList<RunState> open)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var now = time.GetUtcNow();
        List<OpenQuestion> waiting = [.. open.SelectMany(Of).Where(q => q.Step.Until > now)];

        // Most changes are of runs that ask nothing: then nobody's rights are looked up.
        return waiting.Count > 0 && MayAnswer(caller) ? [.. waiting.Where(q => IsFor(q.Question.Audience, caller)).OrderBy(q => q.Step.Until)] : [];
    }

    private static IEnumerable<OpenQuestion> Of(RunState run) =>
        run.Strands.Values.Select(s => s.Current).Where(c => c is { Question: not null, Answer: null }).Select(c => new OpenQuestion(run, c!, c!.Question!));

    private static FieldError? Problem(Question question, string? answer) => Problem(question.Kind, question.Options, answer, "/answer");

    /// <summary>What is wrong with an answer.</summary>
    /// <param name="kind">What the question wants.</param>
    /// <param name="options">What to choose from.</param>
    /// <param name="answer">The answer.</param>
    /// <param name="path">Where it stands.</param>
    /// <returns>The error, or <see langword="null"/>.</returns>
    internal static FieldError? Problem(QuestionKind kind, IReadOnlyList<QuestionOption> options, string? answer, string path)
    {
        string[]? allowed = kind switch
        {
            QuestionKind.Confirm => AutomationReader.Confirmations,
            QuestionKind.Choose => [.. options.Select(o => o.Key)],
            _ => null,
        };
        return string.IsNullOrEmpty(answer) ? CommonErrors.RequiredAt(path)
            : allowed is not null ? allowed.Contains(answer) ? null : CommonErrors.NotAllowedAt(path, allowed)
            : answer.Length > AutomationReader.MaxAnswer ? CommonErrors.TooLongAt(path, AutomationReader.MaxAnswer)
            : null;
    }

    private bool MayAnswer(Caller caller) => rights.HasPermission(caller.User, PermissionCode.FromTrusted(AutomationPermissions.Answer), time.GetUtcNow());

    private bool IsFor(QuestionAudience audience, Caller caller) => audience.Users.Contains(caller.User.Value)
        || (Guid.TryParse(caller.Workstation, out var workstation) && audience.Workstations.Contains(workstation))
        || audience.Groups.Any(g => groups.Get(UserGroupId.From(g)).TryGetValue(out var group, out _) && group.Members.Contains(caller.User));
}

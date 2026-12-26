using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Watchpoint.Alarms.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Alarms.Internal.Procedures;

/// <summary>Validation of procedure documents and answers, and the reachable steps (spec ALM §12; the same walk as the UI's <c>reachableSteps</c>).</summary>
internal static partial class ProcedureRules
{
    public const int MaxSteps = 100;

    public const int MaxAnswerLength = 2000;

    public static readonly TimeSpan MaxWait = TimeSpan.FromHours(24);

    /// <summary>Validates a procedure document: name, 1–100 steps, step ids, branches (existing, forward only), parameters per kind.</summary>
    /// <param name="procedure">The procedure.</param>
    /// <returns>One field error per problem.</returns>
    public static IReadOnlyList<FieldError> Validate(Procedure procedure)
    {
        ArgumentNullException.ThrowIfNull(procedure);
        var errors = new List<FieldError>();
        if (procedure.Name is null || string.IsNullOrWhiteSpace(procedure.Name.ToString()))
        {
            errors.Add(Field("/name", AlarmErrors.ProcedureStepsRange));
        }

        var steps = procedure.Steps ?? [];
        if (steps.Count is 0 or > MaxSteps)
        {
            errors.Add(Field("/steps", AlarmErrors.ProcedureStepsRange, ("max", MaxSteps)));
        }

        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var i = 0; i < steps.Count; i++)
        {
            var id = steps[i].Id;
            if (id is null || !StepId().IsMatch(id))
            {
                errors.Add(Field($"/steps/{i}/id", AlarmErrors.ProcedureStepIdInvalid));
            }
            else if (!positions.TryAdd(id, i))
            {
                errors.Add(Field($"/steps/{i}/id", AlarmErrors.ProcedureStepIdDuplicate, ("id", id)));
            }
        }

        for (var i = 0; i < steps.Count; i++)
        {
            var step = steps[i];
            if (ParametersProblem(step) is { } expected)
            {
                errors.Add(Field($"/steps/{i}/parameters", AlarmErrors.ProcedureParametersInvalid, ("expected", expected)));
            }

            var branches = step.Branches ?? [];
            for (var j = 0; j < branches.Count; j++)
            {
                var branch = branches[j];
                if (branch.GotoStepId is null || !positions.TryGetValue(branch.GotoStepId, out var target))
                {
                    errors.Add(Field($"/steps/{i}/branches/{j}/gotoStepId", AlarmErrors.ProcedureBranchUnknown, ("id", branch.GotoStepId)));
                }
                else if (target <= i)
                {
                    errors.Add(Field($"/steps/{i}/branches/{j}/gotoStepId", AlarmErrors.ProcedureBranchCycle, ("id", branch.GotoStepId)));
                }

                if (Choices(step) is { } choices && !choices.Contains(branch.Answer))
                {
                    errors.Add(Field($"/steps/{i}/branches/{j}/answer", AlarmErrors.ProcedureParametersInvalid, ("expected", "one of the step's choices")));
                }
            }
        }

        return errors;
    }

    /// <summary>The steps the operator goes through: a step whose answer matches a branch jumps to the branch's step; unanswered steps do not jump.</summary>
    /// <param name="procedure">The procedure.</param>
    /// <param name="answers">The answers so far.</param>
    /// <returns>The reachable steps, in order.</returns>
    public static IReadOnlyList<ProcedureStep> Reachable(Procedure procedure, IReadOnlyDictionary<string, ProcedureAnswer> answers)
    {
        ArgumentNullException.ThrowIfNull(procedure);
        ArgumentNullException.ThrowIfNull(answers);
        var steps = procedure.Steps;
        var result = new List<ProcedureStep>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        while (index < steps.Count && seen.Add(steps[index].Id))
        {
            var step = steps[index];
            result.Add(step);
            var branch = answers.TryGetValue(step.Id, out var answer) ? step.Branches?.FirstOrDefault(b => b.Answer == answer.Value) : null;
            var target = branch is null ? -1 : steps.ToList().FindIndex(s => s.Id == branch.GotoStepId);
            index = target > index ? target : index + 1;
        }

        return result;
    }

    /// <summary>The mandatory reachable steps without an answer: closing is refused while any remain.</summary>
    /// <param name="procedure">The procedure.</param>
    /// <param name="answers">The answers.</param>
    /// <returns>Their ids.</returns>
    public static IReadOnlyList<string> Missing(Procedure procedure, IReadOnlyDictionary<string, ProcedureAnswer> answers) =>
        [.. Reachable(procedure, answers).Where(s => s.Mandatory && !answers.ContainsKey(s.Id)).Select(s => s.Id)];

    /// <summary>Checks an answer against its step's kind.</summary>
    /// <param name="step">The step.</param>
    /// <param name="value">The answer.</param>
    /// <returns><see langword="null"/> when valid, else a description of what is expected.</returns>
    public static string? AnswerProblem(ProcedureStep step, string? value)
    {
        ArgumentNullException.ThrowIfNull(step);
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaxAnswerLength)
        {
            return "a value of 1–2000 characters";
        }

        switch (step.Kind)
        {
            case ProcedureStepKind.Instruction:
                return value == "done" ? null : "done";
            case ProcedureStepKind.Checklist:
                var count = Array(step, "items")?.GetArrayLength() ?? 0;
                var ticked = value.Split(',').Select(t => int.TryParse(t, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : -1).ToHashSet();
                return ticked.SetEquals(Enumerable.Range(0, count)) ? null : "the indexes of all items, comma-separated";
            case ProcedureStepKind.Question:
                return Choices(step)?.Contains(value) == true ? null : "one of the step's choices";
            case ProcedureStepKind.Input:
                return Text(step, "type") switch
                {
                    "number" => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) ? null : "a number",
                    "choice" => Choices(step)?.Contains(value) == true ? null : "one of the step's choices",
                    "photo" => PhotoOf(step, value) is null ? "the id of a file sent for the alarm" : null,
                    _ => null,
                };
            case ProcedureStepKind.Call:
                return value == "called" ? null : "called";
            case ProcedureStepKind.Action:
                return Guid.TryParse(value, out var command) && command != Guid.Empty ? null : "the id of the accepted command";
            case ProcedureStepKind.Wait:
                return value == "waited" ? null : "waited";
            default:
                return "a known step kind";
        }
    }

    /// <summary>The file an answer to a photo step names.</summary>
    /// <param name="step">The step.</param>
    /// <param name="value">The answer.</param>
    /// <returns>The file, or <see langword="null"/> when the step asks for no photo or the answer is no file.</returns>
    public static FileId? PhotoOf(ProcedureStep step, string? value)
    {
        ArgumentNullException.ThrowIfNull(step);
        return step.Kind == ProcedureStepKind.Input && Text(step, "type") == "photo" && Guid.TryParse(value, out var id) && id != Guid.Empty ? FileId.From(id) : null;
    }

    /// <summary>The duration of a wait step.</summary>
    /// <param name="step">The step.</param>
    /// <returns>The duration, or <see langword="null"/>.</returns>
    public static TimeSpan? WaitDuration(ProcedureStep step) => Text(step, "duration") is { } d && TryDuration(d, out var span) ? span : null;

    private static string? ParametersProblem(ProcedureStep step)
    {
        var p = step.Parameters;
        if (p is { ValueKind: not (JsonValueKind.Object or JsonValueKind.Null or JsonValueKind.Undefined) })
        {
            return "an object";
        }

        switch (step.Kind)
        {
            case ProcedureStepKind.Checklist:
                return Array(step, "items") is { } items && items.GetArrayLength() is >= 1 and <= 50 && items.EnumerateArray().All(Label) ? null : "items: 1–50 labels";
            case ProcedureStepKind.Question:
                return Choices(step) is { Count: >= 2 } ? null : "choices: at least 2 { value, label } with distinct values";
            case ProcedureStepKind.Input:
                var type = Text(step, "type");
                if (type is not ("text" or "number" or "choice" or "photo"))
                {
                    return "type: text, number, choice or photo";
                }

                return type == "choice" && Choices(step) is not { Count: >= 1 } ? "choices for a choice input" : null;
            case ProcedureStepKind.Call:
                return Text(step, "contactSource") switch
                {
                    "location" => null,
                    "fixed" => Text(step, "phone") is not null || Text(step, "intercomDevice") is not null ? null : "phone or intercomDevice for a fixed contact",
                    _ => "contactSource: location or fixed",
                };
            case ProcedureStepKind.Action:
                var hasCommand = p is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.Object
                    && c.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String && path.GetString()!.Length > 0;
                var hasAutomation = Text(step, "automation") is not null;
                return hasCommand != hasAutomation ? null : "either command { path, arguments?, device? } or automation";
            case ProcedureStepKind.Wait:
                return WaitDuration(step) is { } d && d > TimeSpan.Zero && d <= MaxWait ? null : "duration: an ISO 8601 duration up to PT24H";
            default:
                return null;
        }
    }

    private static bool TryDuration(string text, out TimeSpan span)
    {
        try
        {
            span = System.Xml.XmlConvert.ToTimeSpan(text);
            return true;
        }
        catch (FormatException)
        {
            span = default;
            return false;
        }
        catch (OverflowException)
        {
            span = default;
            return false;
        }
    }

    private static bool Label(JsonElement e) =>
        (e.ValueKind == JsonValueKind.String && e.GetString()!.Length > 0) || e.ValueKind == JsonValueKind.Object;

    private static JsonElement? Array(ProcedureStep step, string name) =>
        step.Parameters is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array ? a : null;

    private static string? Text(ProcedureStep step, string name) =>
        step.Parameters is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var t) && t.ValueKind == JsonValueKind.String && t.GetString() is { Length: > 0 } s
            ? s
            : null;

    private static HashSet<string>? Choices(ProcedureStep step)
    {
        if (Array(step, "choices") is not { } array)
        {
            return null;
        }

        var values = new HashSet<string>(StringComparer.Ordinal);
        foreach (var choice in array.EnumerateArray())
        {
            if (choice.ValueKind != JsonValueKind.Object || !choice.TryGetProperty("value", out var v) || v.ValueKind != JsonValueKind.String
                || v.GetString() is not { Length: > 0 } value || !values.Add(value))
            {
                return [];
            }
        }

        return values;
    }

    private static FieldError Field(string path, string code, params (string Name, object? Value)[] args) =>
        new(path, ErrorCode.FromTrusted(code), args.ToDictionary(a => a.Name, a => a.Value));

    [GeneratedRegex("^[a-z0-9-]{1,32}$")]
    private static partial Regex StepId();
}

using System.Text.Json;
using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Automations.Internal.Engine;
using Watchpoint.Configuration.Contracts;
using Watchpoint.Expressions.Contracts;
using Watchpoint.Kernel.Ids;
using Watchpoint.Kernel.Results;

namespace Watchpoint.Automations.Internal.Compile;

/// <summary>What one document cannot say about automations that start each other (spec AUT §5.2): whether they fit, whether they go in a circle, and what a proof is needed for.</summary>
internal static class AutomationCalls
{
    /// <summary>An automation and all it can start, directly or through others, each once.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="find">Finds another one.</param>
    /// <returns>The automations, the first one first.</returns>
    public static IReadOnlyList<Automation> WithCalled(Automation automation, Func<AutomationId, Automation?> find)
    {
        ArgumentNullException.ThrowIfNull(automation);
        ArgumentNullException.ThrowIfNull(find);
        List<Automation> found = [automation];
        for (var i = 0; i < found.Count; i++)
        {
            foreach (var called in CalledBy(found[i]).Where(c => !found.Exists(f => f.Id == c)))
            {
                if (find(called) is { } next)
                {
                    found.Add(next);
                }
            }
        }

        return found;
    }

    /// <summary>The automations an automation names.</summary>
    /// <param name="automation">The automation.</param>
    /// <returns>Them, each once.</returns>
    public static IEnumerable<AutomationId> CalledBy(Automation automation)
    {
        ArgumentNullException.ThrowIfNull(automation);
        return automation.Steps.OfType<Step.StartAutomation>().Select(s => s.Automation).Distinct();
    }

    /// <summary>Checks the calls of an automation.</summary>
    /// <param name="compilation">The automation that calls.</param>
    /// <param name="find">Finds the others, as they will be.</param>
    /// <returns>The problems. An automation that is not there is a missing reference, which is found elsewhere.</returns>
    public static IEnumerable<Problem> Check(Compilation compilation, Func<AutomationId, Automation?> find)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(find);
        if (compilation.Automation is not { } automation)
        {
            yield break;
        }

        foreach (var step in automation.Steps.OfType<Step.StartAutomation>())
        {
            var at = step.Path + "/automationId";
            if (step.Automation == automation.Id)
            {
                yield return Fields.Error(AutomationErrors.CallCircle, at, ("automations", $"{automation.Name.Default} → {automation.Name.Default}"));
                continue;
            }

            if (find(step.Automation) is not { } called)
            {
                continue;
            }

            foreach (var problem in Fit(step, compilation.Gives.GetValueOrDefault(step.Path), called))
            {
                yield return problem;
            }

            if (!called.Enabled)
            {
                yield return Fields.Error(AutomationErrors.CallDisabled, at, ("automation", called.Name.Default)) with { Severity = ProblemSeverity.Warning };
            }

            if (Way([automation, called], find, []) is { } way)
            {
                var names = string.Join(" → ", way.Select(a => a.Name.Default));
                yield return way.Count > 1 && way[^1].Id == automation.Id ? Fields.Error(AutomationErrors.CallCircle, at, ("automations", names))
                    : Fields.Error(AutomationErrors.CallTooDeep, at, ("automations", names), ("max", StartRules.MaxChain));
            }
        }
    }

    /// <summary>Whether a call still fits an automation that changes.</summary>
    /// <param name="caller">The automation that calls.</param>
    /// <param name="called">The one that changes, as it will be.</param>
    /// <returns>Whether every call of it does.</returns>
    public static bool Fits(Compilation caller, Automation called)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(called);
        return caller.Automation is null || !caller.Automation.Steps.OfType<Step.StartAutomation>().Where(s => s.Automation == called.Id)
            .Any(s => Fit(s, caller.Gives.GetValueOrDefault(s.Path), called).Any());
    }

    /// <summary>Whether an automation starts when a rule or a procedure asks for it.</summary>
    /// <param name="automation">The automation, as it will be.</param>
    /// <param name="given">What it is given.</param>
    /// <param name="byHand">Whether an operator starts it, in a procedure.</param>
    /// <returns>Whether it does.</returns>
    public static bool Starts(Automation automation, JsonElement? given, bool byHand)
    {
        ArgumentNullException.ThrowIfNull(automation);
        List<FieldError> errors = [];
        if (automation.Enabled && (byHand ? automation.Trigger is Trigger.Manual : automation.Trigger is Trigger.Called))
        {
            GivenValues.Read(automation.Trigger.Given, given, errors);
            return errors.Count == 0;
        }

        return false;
    }

    /// <summary>Whether what a step gives is what the other automation takes.</summary>
    private static IEnumerable<Problem> Fit(Step.StartAutomation step, IReadOnlyDictionary<string, ExprType?>? given, Automation called)
    {
        if (called.Trigger is not Trigger.Called { Parameters: var parameters })
        {
            yield return Fields.Error(AutomationErrors.CallNotCalled, step.Path + "/automationId", ("automation", called.Name.Default));
            yield break;
        }

        foreach (var parameter in parameters.Where(p => p.Required && given?.ContainsKey(p.Name) != true))
        {
            yield return Fields.Error(CommonErrorCodes.ValueRequired.Value, $"{step.Path}/parameters/{parameter.Name}");
        }

        foreach (var (name, type) in given ?? new Dictionary<string, ExprType?>())
        {
            if (parameters.FirstOrDefault(p => p.Name == name) is not { } parameter)
            {
                yield return Fields.Error(CommonErrorCodes.ValueNotAllowed.Value, $"{step.Path}/parameters/{name}", ("allowed", parameters.Select(p => p.Name).ToList()));
            }
            else if (type is not null && !FlowCompiler.Fits(parameter.Type, type))
            {
                yield return Fields.Error(AutomationErrors.ValueType, $"{step.Path}/parameters/{name}", ("expected", GivenValues.NameOf(parameter.Type)), ("actual", GivenValues.NameOf(type)));
            }
        }
    }

    /// <summary>A way of calls that comes back to its first automation, or has more automations in a row than may be; <see langword="null"/> when there is none.</summary>
    /// <param name="way">The automations so far.</param>
    /// <param name="find">Finds the next ones.</param>
    /// <param name="seen">How far down each automation was looked at. Automations that share others are not walked again by every way: from the same depth or a smaller
    /// one nothing else is found.</param>
    private static List<Automation>? Way(List<Automation> way, Func<AutomationId, Automation?> find, Dictionary<AutomationId, int> seen)
    {
        if (seen.TryGetValue(way[^1].Id, out var depth) && way.Count <= depth)
        {
            return null;
        }

        seen[way[^1].Id] = way.Count;
        foreach (var next in CalledBy(way[^1]))
        {
            // A circle that does not come back to the first one is reported with the automations in it.
            if (find(next) is not { } called || (called.Id != way[0].Id && way.Exists(a => a.Id == called.Id)))
            {
                continue;
            }

            List<Automation> longer = [.. way, called];
            if (called.Id == way[0].Id || longer.Count > StartRules.MaxChain)
            {
                return longer;
            }

            if (Way(longer, find, seen) is { } found)
            {
                return found;
            }
        }

        return null;
    }
}

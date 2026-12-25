using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Configuration.Contracts;

namespace Watchpoint.Automations.Internal.Compile;

/// <summary>The order of the steps (spec AUT §5): in each flow one first step, one next step per outcome, no way back.</summary>
/// <param name="First">The first step of each flow, by the key of the flow.</param>
/// <param name="Next">The next step by step and branch; no entry: the flow ends there.</param>
/// <param name="Before">The steps that may have run before a step.</param>
/// <param name="Holders">The step that holds a flow, by the key of the flow; the flow of the automation has none.</param>
internal sealed record FlowGraph(IReadOnlyDictionary<string, string> First, IReadOnlyDictionary<(string Step, string Branch), string> Next,
    IReadOnlyDictionary<string, IReadOnlySet<string>> Before, IReadOnlyDictionary<string, Step> Holders)
{
    /// <summary>Gets the step an automation starts with.</summary>
    public string Start => First[string.Empty];

    /// <summary>Orders the steps.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="problems">Where problems go.</param>
    /// <returns>The graph, or <see langword="null"/> when it has a problem.</returns>
    public static FlowGraph? Build(Automation automation, List<Problem> problems)
    {
        ArgumentNullException.ThrowIfNull(automation);
        ArgumentNullException.ThrowIfNull(problems);
        var before = problems.Count;
        Dictionary<string, string> first = new(StringComparer.Ordinal);
        Dictionary<(string, string), string> next = [];
        Dictionary<string, IReadOnlySet<string>> reached = new(StringComparer.Ordinal);
        Dictionary<string, Step> holders = new(StringComparer.Ordinal);
        Order(automation.Flow, new HashSet<string>(StringComparer.Ordinal));
        return problems.Count > before ? null : new FlowGraph(first, next, reached, holders);

        // What a flow may have before it is what its holder has; after the holder come all of its steps.
        void Order(Flow flow, IReadOnlySet<string> outside)
        {
            if (Sorted(flow, next, problems) is not { } order)
            {
                return;
            }

            first[flow.Key] = order[0].Id;
            var seen = flow.Steps.ToDictionary(s => s.Id, _ => new HashSet<string>(outside, StringComparer.Ordinal), StringComparer.Ordinal);
            foreach (var step in order)
            {
                reached[step.Id] = seen[step.Id];
                foreach (var inner in step.Flows)
                {
                    holders[inner.Key] = step;
                    Order(inner, seen[step.Id]);
                }

                foreach (var to in next.Where(n => n.Key.Item1 == step.Id).Select(n => n.Value))
                {
                    seen[to].UnionWith(seen[step.Id]);
                    seen[to].Add(step.Id);
                    seen[to].UnionWith(Inside(step));
                }
            }
        }
    }

    private static IEnumerable<string> Inside(Step step) => step.Flows.SelectMany(f => f.Steps).SelectMany(s => Inside(s).Append(s.Id));

    /// <summary>The steps of one flow, each after everything that leads to it; <see langword="null"/> when it has a problem.</summary>
    private static List<Step>? Sorted(Flow flow, Dictionary<(string, string), string> next, List<Problem> problems)
    {
        var before = problems.Count;
        var steps = flow.Steps.ToDictionary(s => s.Id, StringComparer.Ordinal);
        if (steps.Count == 0)
        {
            problems.Add(Fields.Error(AutomationErrors.FlowEmpty, flow.Path + "/nodes"));
            return null;
        }

        foreach (var edge in flow.Edges)
        {
            if (!steps.TryGetValue(edge.From, out var from))
            {
                problems.Add(Fields.Error(AutomationErrors.FlowStepUnknown, edge.Path + "/from", ("step", edge.From)));
            }
            else if (!steps.ContainsKey(edge.To))
            {
                problems.Add(Fields.Error(AutomationErrors.FlowStepUnknown, edge.Path + "/to", ("step", edge.To)));
            }
            else if (from.Ends || (from.Branches.Count == 0 ? edge.Branch is not null : edge.Branch is null || !from.Branches.Contains(edge.Branch)))
            {
                problems.Add(Fields.Error(AutomationErrors.FlowBranchUnknown, edge.Path, ("step", edge.From), ("branch", edge.Branch), ("allowed", from.Branches)));
            }
            else if (!next.TryAdd((edge.From, edge.Branch ?? string.Empty), edge.To))
            {
                problems.Add(Fields.Error(AutomationErrors.FlowBranchTwice, edge.Path, ("step", edge.From), ("branch", edge.Branch)));
            }
        }

        if (problems.Count > before)
        {
            return null;
        }

        // Steps are taken once everything that leads to them is taken; what is left leads back to itself.
        var open = steps.Keys.ToDictionary(id => id, id => next.Count(n => n.Value == id), StringComparer.Ordinal);
        var first = flow.Steps.Where(s => open[s.Id] == 0).ToList();
        Queue<Step> ready = new(first);
        List<Step> taken = [];
        while (ready.TryDequeue(out var step))
        {
            taken.Add(step);
            foreach (var to in next.Where(n => n.Key.Item1 == step.Id).Select(n => n.Value))
            {
                if (--open[to] == 0)
                {
                    ready.Enqueue(steps[to]);
                }
            }
        }

        if (taken.Count < steps.Count)
        {
            problems.Add(Fields.Error(AutomationErrors.FlowCycle, flow.Path + "/edges", ("steps", flow.Steps.Except(taken).Select(s => s.Id).ToList())));
            return null;
        }

        if (first.Count > 1)
        {
            problems.Add(Fields.Error(AutomationErrors.FlowStart, flow.Path + "/edges", ("steps", first.Select(s => s.Id).ToList())));
            return null;
        }

        return taken;
    }
}

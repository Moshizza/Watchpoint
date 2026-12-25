using Watchpoint.Automations.Contracts;
using Watchpoint.Automations.Internal.Document;
using Watchpoint.Configuration.Contracts;

namespace Watchpoint.Automations.Internal.Compile;

/// <summary>The order of the steps of a flow (spec AUT §5): one first step, one next step per outcome, no way back.</summary>
/// <param name="Start">The first step.</param>
/// <param name="Next">The next step by step and branch; no entry: the run ends there.</param>
/// <param name="Before">The steps that may have run before a step.</param>
internal sealed record FlowGraph(string Start, IReadOnlyDictionary<(string Step, string Branch), string> Next, IReadOnlyDictionary<string, IReadOnlySet<string>> Before)
{
    /// <summary>Orders the steps.</summary>
    /// <param name="automation">The automation.</param>
    /// <param name="problems">Where problems go.</param>
    /// <returns>The graph, or <see langword="null"/> when it has a problem.</returns>
    public static FlowGraph? Build(Automation automation, List<Problem> problems)
    {
        ArgumentNullException.ThrowIfNull(automation);
        ArgumentNullException.ThrowIfNull(problems);
        var before = problems.Count;
        var steps = automation.Steps.ToDictionary(s => s.Id, StringComparer.Ordinal);
        if (steps.Count == 0)
        {
            problems.Add(Fields.Error(AutomationErrors.FlowEmpty, "/nodes"));
            return null;
        }

        Dictionary<(string, string), string> next = [];
        foreach (var edge in automation.Edges)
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
        var first = steps.Keys.Where(id => open[id] == 0).ToList();
        var reached = steps.Keys.ToDictionary(id => id, _ => new HashSet<string>(StringComparer.Ordinal), StringComparer.Ordinal);
        Queue<string> ready = new(first);
        HashSet<string> taken = new(StringComparer.Ordinal);
        while (ready.TryDequeue(out var id))
        {
            taken.Add(id);
            foreach (var to in next.Where(n => n.Key.Item1 == id).Select(n => n.Value))
            {
                reached[to].UnionWith(reached[id]);
                reached[to].Add(id);
                if (--open[to] == 0)
                {
                    ready.Enqueue(to);
                }
            }
        }

        if (taken.Count < steps.Count)
        {
            problems.Add(Fields.Error(AutomationErrors.FlowCycle, "/edges", ("steps", automation.Steps.Select(s => s.Id).Where(id => !taken.Contains(id)).ToList())));
            return null;
        }

        if (first.Count > 1)
        {
            problems.Add(Fields.Error(AutomationErrors.FlowStart, "/edges", ("steps", first)));
            return null;
        }

        return new FlowGraph(first[0], next, reached.ToDictionary(r => r.Key, r => (IReadOnlySet<string>)r.Value, StringComparer.Ordinal));
    }
}

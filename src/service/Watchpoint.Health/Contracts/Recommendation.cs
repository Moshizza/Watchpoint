using Watchpoint.Kernel.Text;

namespace Watchpoint.Health.Contracts;

/// <summary>A capacity advisor recommendation (spec HLT §7).</summary>
/// <param name="Rule">The advisor rule key, e.g. <c>pipeline.addNode</c>.</param>
/// <param name="Severity">How urgent it is (<see cref="HealthStatus.Warning"/> or <see cref="HealthStatus.Error"/>).</param>
/// <param name="Action">The translatable action text.</param>
/// <param name="Evidence">The metrics that triggered it.</param>
/// <param name="HelpKey">The documentation key of the action.</param>
/// <param name="At">When the rule was evaluated.</param>
public sealed record Recommendation(string Rule, HealthStatus Severity, Message Action, IReadOnlyList<HealthMetric> Evidence, string HelpKey, DateTimeOffset At);

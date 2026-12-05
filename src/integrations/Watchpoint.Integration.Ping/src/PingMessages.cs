namespace Watchpoint.Integration.Ping;

/// <summary>The message keys the connector emits, resolved as <c>packages.watchpoint.integration.ping.&lt;key&gt;</c> (PING-U-020).</summary>
internal static class PingMessages
{
    public const string TestSummary = "messages.test.summary";
    public const string IcmpNotPermitted = "messages.icmp.not_permitted";
    public const string TargetUnknown = "messages.target.unknown";
    public const string CheckNowResult = "messages.diagnostics.checkNow";
    public const string TracerouteResult = "messages.diagnostics.traceroute";
    public const string ResolveResult = "messages.diagnostics.resolve";
    public const string ResolveFailed = "messages.diagnostics.resolveFailed";
    public const string SummaryResult = "messages.diagnostics.summary";
    public const string DiagnosticUp = "diagnostics.up";
    public const string DiagnosticDegraded = "diagnostics.degraded";
    public const string DiagnosticDown = "diagnostics.down";
    public const string DiagnosticUnknown = "diagnostics.unknown";
    public const string DiagnosticSkipped = "diagnostics.roundsSkipped";
    public const string DiagnosticAverage = "diagnostics.averageCheckMs";

    /// <summary>Every key above, for the translation coverage test.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        TestSummary, IcmpNotPermitted, TargetUnknown, CheckNowResult, TracerouteResult, ResolveResult, ResolveFailed, SummaryResult,
        DiagnosticUp, DiagnosticDegraded, DiagnosticDown, DiagnosticUnknown, DiagnosticSkipped, DiagnosticAverage,
    ];
}

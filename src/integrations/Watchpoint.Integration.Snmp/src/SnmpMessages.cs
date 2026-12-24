namespace Watchpoint.Integration.Snmp;

/// <summary>The message keys the connector emits, resolved as <c>packages.watchpoint.integration.snmp.&lt;key&gt;</c> (SNMP-U-022).</summary>
internal static class SnmpMessages
{
    public const string TestSummary = "messages.test.summary";
    public const string AgentUnreachable = "messages.agent.unreachable";
    public const string AuthenticationFailed = "messages.agent.authenticationFailed";
    public const string SecretMissing = "messages.agent.secretMissing";
    public const string NotWritable = "messages.command.notWritable";
    public const string WrongValue = "messages.command.wrongValue";
    public const string SetFailed = "messages.command.setFailed";
    public const string CommandTimeout = "messages.command.timeout";
    public const string DiagnosticOnline = "diagnostics.agentsOnline";
    public const string DiagnosticUnreachable = "diagnostics.agentsUnreachable";
    public const string DiagnosticConfigError = "diagnostics.agentsConfigError";
    public const string DiagnosticSkipped = "diagnostics.pollsSkipped";
    public const string DiagnosticTrapPort = "diagnostics.trapPort";
    public const string DiagnosticTraps = "diagnostics.trapsReceived";
    public const string DiagnosticUnknownSources = "diagnostics.trapsUnknownSource";
    public const string DiagnosticInformsForgotten = "diagnostics.informsForgotten";
    public const string GetResult = "messages.diagnostics.get";
    public const string WalkResult = "messages.diagnostics.walk";
    public const string SetResult = "messages.diagnostics.set";
    public const string ImportMibResult = "messages.diagnostics.importMib";
    public const string LookupResult = "messages.diagnostics.lookup";
    public const string TrapsResult = "messages.diagnostics.traps";
    public const string StatsResult = "messages.diagnostics.stats";

    /// <summary>Every key above, for the translation coverage test.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        TestSummary, AgentUnreachable, AuthenticationFailed, SecretMissing, NotWritable, WrongValue, SetFailed, CommandTimeout,
        DiagnosticOnline, DiagnosticUnreachable, DiagnosticConfigError, DiagnosticSkipped, DiagnosticTrapPort, DiagnosticTraps,
        DiagnosticUnknownSources, DiagnosticInformsForgotten, GetResult, WalkResult, SetResult, ImportMibResult, LookupResult, TrapsResult, StatsResult,
    ];
}

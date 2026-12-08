namespace Watchpoint.Integration.Snmp;

/// <summary>The message keys the connector emits, resolved as <c>packages.watchpoint.integration.snmp.&lt;key&gt;</c> (SNMP-U-022).</summary>
internal static class SnmpMessages
{
    public const string TestSummary = "messages.test.summary";
    public const string AgentUnreachable = "messages.agent.unreachable";
    public const string AuthenticationFailed = "messages.agent.authenticationFailed";
    public const string SecretMissing = "messages.agent.secretMissing";
    public const string DeviceUnknown = "messages.command.deviceUnknown";
    public const string NotWritable = "messages.command.notWritable";
    public const string WrongValue = "messages.command.wrongValue";
    public const string SetFailed = "messages.command.setFailed";

    /// <summary>Every key above, for the translation coverage test.</summary>
    public static IReadOnlyList<string> All { get; } =
    [
        TestSummary, AgentUnreachable, AuthenticationFailed, SecretMissing, DeviceUnknown, NotWritable, WrongValue, SetFailed,
    ];
}

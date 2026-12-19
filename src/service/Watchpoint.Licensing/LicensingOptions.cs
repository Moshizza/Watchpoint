namespace Watchpoint.Licensing;

/// <summary>Settings of the licensing module (spec LIC §12).</summary>
public sealed class LicensingOptions
{
    /// <summary>The configuration section name.</summary>
    public const string SectionName = "Licensing";

    /// <summary>The local file the clock guard mirrors its signed record to (spec LIC §7.6), alongside the database row.</summary>
    public string ClockGuardFilePath { get; set; } = OperatingSystem.IsWindows()
        ? @"C:\ProgramData\Watchpoint\clock-guard.json"
        : "/var/lib/watchpoint/clock-guard.json";

    /// <summary>How often validation re-runs after the start-up check (spec LIC §7).</summary>
    public TimeSpan ValidationInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The local file this installation's id is persisted to (spec LIC §4 <c>site.installationId</c>).</summary>
    public string InstallationIdFilePath { get; set; } = OperatingSystem.IsWindows()
        ? @"C:\ProgramData\Watchpoint\installation-id"
        : "/var/lib/watchpoint/installation-id";
}

namespace Watchpoint.Licensing;

/// <summary>Settings of the licensing module (spec LIC §12).</summary>
public sealed class LicensingOptions
{
    /// <summary>The configuration section name.</summary>
    public const string SectionName = "Licensing";

    /// <summary>The node data folder (<c>Paths:Data</c>, set by the host); <see cref="ClockGuardFilePath"/> and
    /// <see cref="InstallationIdFilePath"/> live below it, the same convention other modules use (e.g.
    /// <c>Watchpoint.Secrets.Contracts.SecretsOptions.DataDirectory</c>).</summary>
    public string DataDirectory { get; set; } = string.Empty;

    /// <summary>The local file the clock guard mirrors its signed record to (spec LIC §7.6), alongside the database row.</summary>
    public string ClockGuardFilePath => Path.Join(DataDirectory, "licensing", "clock-guard.json");

    /// <summary>How often validation re-runs after the start-up check (spec LIC §7).</summary>
    public TimeSpan ValidationInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The local file this installation's id is persisted to (spec LIC §4 <c>site.installationId</c>).</summary>
    public string InstallationIdFilePath => Path.Join(DataDirectory, "licensing", "installation-id");
}

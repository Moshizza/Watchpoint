namespace Watchpoint.Licensing;

/// <summary>Settings of the licensing module (spec LIC §12).</summary>
public sealed class LicensingOptions
{
    /// <summary>The configuration section name.</summary>
    public const string SectionName = "Licensing";

    /// <summary>The node data folder (<c>Paths:Data</c>, set by the host); <see cref="RecordFilePath"/> and
    /// <see cref="InstallationIdFilePath"/> live below it, the same convention other modules use (e.g.
    /// <c>Watchpoint.Secrets.Contracts.SecretsOptions.DataDirectory</c>).</summary>
    public string DataDirectory { get; set; } = string.Empty;

    /// <summary>The signed file of this node: its copy of the record, its clock and its last evaluation (spec LIC §7.7).</summary>
    public string RecordFilePath => Path.Join(DataDirectory, "licensing", "record.json");

    /// <summary>The local file the clock guard of older versions wrote; only read (<see cref="Internal.Validation.OldRecords"/>).</summary>
    public string ClockGuardFilePath => Path.Join(DataDirectory, "licensing", "clock-guard.json");

    /// <summary>How often a node looks whether another one imported a licence (spec LIC §9).</summary>
    public TimeSpan CurrentLicenceCheckInterval { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>This node's id, for the findings about its own hardware and clock.</summary>
    public string NodeId { get; set; } = "local";

    /// <summary>The start of the trial, as older versions wrote it; only read.</summary>
    public string TrialFilePath => Path.Join(DataDirectory, "licensing", "trial.json");

    /// <summary>The last known status, as older versions wrote it; only read.</summary>
    public string LastStatusFilePath => Path.Join(DataDirectory, "licensing", "last-status.json");

    /// <summary>How often validation re-runs after the start-up check (spec LIC §7).</summary>
    public TimeSpan ValidationInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>The id of the site (<c>Site:Id</c>), the installation id of spec LIC §4.</summary>
    public Guid SiteId { get; set; }

    /// <summary>The licensing portal (<c>Licensing:PortalUrl</c>, <c>https</c> only); empty: nothing is ever called.</summary>
    public string PortalUrl { get; set; } = string.Empty;

    /// <summary>Base64 SHA-256 of the portal's public key (<c>Licensing:PortalKeyPin</c>), checked on top of the system's trust.</summary>
    public string PortalKeyPin { get; set; } = string.Empty;

    /// <summary>The file in which older versions kept a per-node installation id; only read.</summary>
    public string InstallationIdFilePath => Path.Join(DataDirectory, "licensing", "installation-id");
}

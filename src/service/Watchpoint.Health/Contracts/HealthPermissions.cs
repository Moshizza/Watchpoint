namespace Watchpoint.Health.Contracts;

/// <summary>The permissions of the health module (spec HLT §9, RGT catalogue).</summary>
public static class HealthPermissions
{
    /// <summary>Reads the dashboard, history, recommendations and live topic.</summary>
    public const string View = "admin.health.view";

    /// <summary>Builds and downloads diagnostic bundles.</summary>
    public const string ExportDiagnostics = "admin.diagnostics.export";

    /// <summary>Edits the thresholds document.</summary>
    public const string ConfigureThresholds = "config.system.health";
}

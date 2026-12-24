namespace Watchpoint.Reports.Contracts;

/// <summary>Permission codes of reports (spec RPT §8.3, RGT §4.1).</summary>
public static class ReportPermissions
{
    /// <summary>Run reports: each shows only what its reader may see.</summary>
    public const string Run = "reports.run";

    /// <summary>See the templates of the site in the configuration.</summary>
    public const string ConfigView = "config.reports.view";

    /// <summary>Change them.</summary>
    public const string ConfigEdit = "config.reports.edit";
}

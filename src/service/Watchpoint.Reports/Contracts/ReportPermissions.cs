namespace Watchpoint.Reports.Contracts;

/// <summary>Permission codes of reports (spec RPT §8.3, RGT §4.1).</summary>
public static class ReportPermissions
{
    /// <summary>Run reports: each shows only what its reader may see.</summary>
    public const string Run = "reports.run";

    /// <summary>See how named people work: how many alarms each handled, and how fast. Given to nobody by default.</summary>
    public const string Operators = "reports.operators";

    /// <summary>Have reports made for oneself at set times.</summary>
    public const string Schedule = "reports.schedule";

    /// <summary>See and change the schedules of everybody, and have reports made for other people (with <see cref="Schedule"/>), each with their own rights.</summary>
    public const string ScheduleManage = "reports.schedule.manage";

    /// <summary>See the templates of the site in the configuration.</summary>
    public const string ConfigView = "config.reports.view";

    /// <summary>Change them.</summary>
    public const string ConfigEdit = "config.reports.edit";

    /// <summary>Set, renew and switch off the access of BI tools to the views of the database (spec RPT §7.1).</summary>
    public const string BiManage = "admin.bi.manage";
}

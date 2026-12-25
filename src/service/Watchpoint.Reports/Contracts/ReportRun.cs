namespace Watchpoint.Reports.Contracts;

/// <summary>The formats of a report.</summary>
public enum ReportFormat
{
    /// <summary>One HTML document.</summary>
    Html,

    /// <summary>A workbook with a sheet per table and chart.</summary>
    Xlsx,

    /// <summary>A CSV file per table and chart; a ZIP file when there are several.</summary>
    Csv,

    /// <summary>The document on paper; only on a node that has a browser for it.</summary>
    Pdf,
}

/// <summary>Where a run is.</summary>
public enum ReportRunStatus
{
    /// <summary>It waits for its turn.</summary>
    Queued,

    /// <summary>It is being made.</summary>
    Running,

    /// <summary>Its files are there.</summary>
    Succeeded,

    /// <summary>It ended without files.</summary>
    Failed,
}

/// <summary>A file of a run.</summary>
/// <param name="Format">The format.</param>
/// <param name="FileId">The file in the file store.</param>
/// <param name="Name">Its name.</param>
/// <param name="Size">Its size in bytes.</param>
public sealed record ReportOutput(ReportFormat Format, Guid FileId, string Name, long Size);

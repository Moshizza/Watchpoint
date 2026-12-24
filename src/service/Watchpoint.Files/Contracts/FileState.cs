namespace Watchpoint.Files.Contracts;

/// <summary>The state of a stored file.</summary>
public enum FileState
{
    /// <summary>Uploading or being scanned.</summary>
    Pending,

    /// <summary>Can be read.</summary>
    Available,

    /// <summary>A scanner or the integrity check set it aside.</summary>
    Quarantined,

    /// <summary>Soft deleted.</summary>
    Deleted,
}

using System.Collections.Concurrent;

namespace Watchpoint.Files.Internal.Lifecycle;

/// <summary>What the last checks of this node found; health reads it.</summary>
internal sealed class FileStoreStatus
{
    /// <summary>The directory and the database do not belong together.</summary>
    public const string NotThisDatabase = "fileStoreNotThisDatabase";

    /// <summary>The sweep of blobs without a row would have removed a large part of them.</summary>
    public const string SweepHeld = "fileSweepHeld";

    public string? Problem { get; set; }

    /// <summary>What <c>Files:AdoptStore</c> must say to accept the directory as it is.</summary>
    public string? AdoptValue { get; set; }

    /// <summary>Blobs the integrity check did not find; their files are left alone.</summary>
    public ConcurrentDictionary<string, bool> Missing { get; } = new(StringComparer.Ordinal);
}

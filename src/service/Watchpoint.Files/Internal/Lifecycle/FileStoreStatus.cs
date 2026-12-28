using System.Collections.Concurrent;

namespace Watchpoint.Files.Internal.Lifecycle;

/// <summary>What the last checks of this node found; health reads it.</summary>
internal sealed class FileStoreStatus
{
    /// <summary>The directory and the database do not belong together.</summary>
    public const string NotThisDatabase = "fileStoreNotThisDatabase";

    /// <summary>The sweep of blobs without a row would have removed a large part of them.</summary>
    public const string SweepHeld = "fileSweepHeld";

    /// <summary>This node takes no copies: its disk is at the reserve.</summary>
    public const string CopiesDiskFull = "fileCopiesDiskFull";

    /// <summary>The nodes cannot send each other files.</summary>
    public const string CopiesUnreachable = "fileCopiesUnreachable";

    /// <summary>Ends when the node has prepared the store at its start.</summary>
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string? Problem { get; set; }

    /// <summary>Why this node takes no copies of the other nodes' files.</summary>
    public string? CopyProblem { get; set; }

    /// <summary>The files this node lacks because they are larger than what can be on the way between the nodes.</summary>
    public long CopiesTooLarge { get; set; }

    /// <summary>The files that at most one node of the cluster has, though every node is to have them.</summary>
    public long CopiesAlone { get; set; }

    /// <summary>The files that stay on one node because of their size.</summary>
    public long CopiesLeftOut { get; set; }

    /// <summary>What <c>Files:AdoptStore</c> must say to accept the directory as it is.</summary>
    public string? AdoptValue { get; set; }

    /// <summary>Blobs the integrity check did not find; their files are left alone.</summary>
    public ConcurrentDictionary<string, bool> Missing { get; } = new(StringComparer.Ordinal);
}

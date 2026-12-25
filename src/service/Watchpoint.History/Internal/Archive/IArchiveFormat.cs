using Watchpoint.Storage.Contracts;

namespace Watchpoint.History.Internal.Archive;

/// <summary>The file format of the archive (spec HIS §11).</summary>
internal interface IArchiveFormat
{
    /// <summary>The extension of the files, without a dot.</summary>
    string Extension { get; }

    /// <summary>Writes a file.</summary>
    Task WriteAsync(Stream file, HistoryArchiveTable table, IReadOnlyDictionary<string, string> metadata, IAsyncEnumerable<HistoryArchiveRows> rows, CancellationToken ct);

    /// <summary>Reads some columns of a file, in the order asked.</summary>
    IAsyncEnumerable<HistoryArchiveRows> ReadAsync(Stream file, IReadOnlyList<HistoryArchiveColumn> columns, CancellationToken ct);
}

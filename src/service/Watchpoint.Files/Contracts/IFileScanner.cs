namespace Watchpoint.Files.Contracts;

/// <summary>A malware scanner (spec FIL §6.3).</summary>
public interface IFileScanner
{
    /// <summary>Scans the content; a failure is a verdict, not an exception.</summary>
    /// <param name="content">The bytes, at the start.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The verdict.</returns>
    ValueTask<ScanResult> ScanAsync(Stream content, CancellationToken ct);
}
